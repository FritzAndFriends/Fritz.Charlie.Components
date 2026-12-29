// ChatterMapDirect Component Isolated JavaScript Module

class ChatterMapManager {
    constructor() {
        this.map = null;
        this.maxZoom = 6; // Default max zoom
        this.markerClusterGroups = new Map(); // Separate cluster groups per continent
        this.markers = new Map(); // Map of ID -> {marker, continentCode}
        this.markerToIdMap = new Map(); // Reverse lookup - Leaflet marker -> ID for O(1) lookup
        this.allMarkerData = new Map(); // Store all marker data without adding to map
        this.visibleMarkers = new Set(); // Track currently visible markers
        this.pendingMarkers = new Set(); // Track markers being added to prevent duplicates during async ops
        this.tourActive = false;
        this.tourStops = [];
        this.currentTourIndex = 0;
        this.tourRun = 0; // Goes up with each start and stop, so an older tour that is still waiting gives up
        this.tourFlying = false;
        this.tourLayer = null;
        this.normalMaxZoom = null; // Set while a tour has changed the zoom limits
        this.elementId = null;
        this.dotNetObjectRef = null; // Reference to C# component for callbacks
        this.viewportUpdateThrottle = null;
        this.maxMarkersPerView = 1000; // Limit visible markers per viewport

        // NEW: Pin celebration state
        this.celebrationActive = false;
        this.celebrationTimeout = null;
        this.userNavigationTimeout = null;
    }

    // Initialize the map with the specific element ID, dimensions, and configurable max zoom
    initializeMap(elementId, height, width, lat, lng, zoom, maxZoom = 6) {
        this.elementId = elementId;
        const element = document.getElementById(elementId);

        if (!element) {
            console.error(`Map element with ID ${elementId} not found`);
            return false;
        }

        // Set dimensions
        element.style.height = typeof height === 'number' ? `${height}px` : height;
        element.style.width = typeof width === 'number' ? `${width}px` : width;

        try {
            // Initialize Leaflet map
            this.map = L.map(elementId, {
                zoomControl: true,
                attributionControl: true,
                scrollWheelZoom: true,
                doubleClickZoom: true,
                touchZoom: true,
                boxZoom: true,
                keyboard: true,
                dragging: true
            }).setView([lat, lng], zoom);

            // Add OpenStreetMap tiles with better attribution
            L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
                maxZoom: 19,
                attribution: '&copy; <a href="http://www.openstreetmap.org/copyright" target="_blank" rel="noopener">OpenStreetMap</a> contributors'
            }).addTo(this.map);

            // Initialize continent-specific marker cluster groups to prevent cross-ocean clustering
            this.initializeClusterGroups();

            // Set zoom constraints with configurable max zoom level
            this.map.setMinZoom(2);

            console.log(`Setting max zoom to: ${maxZoom}`);
            this.map.setMaxZoom(maxZoom);

            // Add event listeners for better UX and viewport management
            this.map.on('zoomstart', () => {
                console.log('Map zoom started');
                this.notifyUserNavigationStart();
            });

            this.map.on('zoomend', () => {
                console.log(`Map zoom ended at level ${this.map.getZoom()}`);

                // If user manually zooms out during tour, stop the tour
                if (this.tourActive && !this.tourFlying && this.map.getZoom() <= 2) {
                    console.log('User zoomed out during tour - stopping tour');
                    this.stopTour();
                }

                // Update visible markers based on new viewport
                this.updateVisibleMarkers();

                this.notifyUserNavigationEnd();
            });

            // Add drag event listener to stop tour on manual pan and update viewport
            this.map.on('dragstart', () => {
                if (this.tourActive) {
                    console.log('User started dragging during tour - stopping tour');
                    this.stopTour();
                }
                this.notifyUserNavigationStart();
            });

            this.map.on('dragend', () => {
                // Throttle viewport updates during dragging
                this.throttleViewportUpdate();
                this.notifyUserNavigationEnd();
            });

            this.map.on('moveend', () => {
                // Update visible markers when map movement ends
                this.throttleViewportUpdate();
            });

            console.log(`Map initialized successfully on element ${elementId} with max zoom: ${maxZoom}`);
            return true;
        } catch (error) {
            console.error('Error initializing map:', error);
            return false;
        }
    }

    // Zoom to a specific location with smooth animation (respecting max zoom)
    zoomToLocation(lat, lng, zoom = 5) {
        if (!this.map || this.tourActive) return; // Nothing else moves the map during a tour

        const currentMaxZoom = this.map.getMaxZoom();
        const targetZoom = Math.min(zoom, currentMaxZoom); // Respect configurable max zoom
        console.log(`Zooming to ${lat}, ${lng} at zoom level ${targetZoom} (max: ${currentMaxZoom})`);

        this.map.flyTo([lat, lng], targetZoom, {
            animate: true,
            duration: 2.0,
            easeLinearity: 0.25
        });
    }

    // Get current max zoom level
    getMaxZoom() {
        return this.map ? this.map.getMaxZoom() : 6;
    }

    // Set new max zoom level (can be called after initialization)
    setMaxZoom(maxZoom) {
        if (this.map) {
            this.map.setMaxZoom(maxZoom);
            console.log(`Max zoom level updated to: ${maxZoom}`);
            return true;
        }
        return false;
    }

    // Throttle viewport updates to prevent excessive recalculation during rapid map movements
    throttleViewportUpdate() {
        if (this.viewportUpdateThrottle) {
            clearTimeout(this.viewportUpdateThrottle);
        }

        this.viewportUpdateThrottle = setTimeout(() => {
            this.validateMarkerState();
            this.updateVisibleMarkers();
        }, 150); // Wait 150ms after map movement stops
    }

    // Validate and clean up any inconsistent marker state
    validateMarkerState() {
        // Check for markers in visibleMarkers but not in markers (orphaned tracking)
        for (const markerId of this.visibleMarkers) {
            if (!this.markers.has(markerId)) {
                console.warn(`Removing orphaned visible marker tracking for ${markerId}`);
                this.visibleMarkers.delete(markerId);
            }
        }

        // Check for markers in markers but not in visibleMarkers or allMarkerData (orphaned markers)
        for (const [markerId, markerInfo] of this.markers) {
            if (!this.allMarkerData.has(markerId)) {
                console.warn(`Removing orphaned marker ${markerId} from map`);
                this.removeMarkerFromMap(markerId);
                this.visibleMarkers.delete(markerId);
            }
        }
    }

    // Update visible markers based on current viewport and zoom level
    async updateVisibleMarkers() {
        if (!this.map || this.allMarkerData.size === 0) return;

        const bounds = this.map.getBounds();
        const zoom = this.map.getZoom();

        // Expand bounds slightly to include markers just outside viewport
        const expandedBounds = bounds.pad(0.1);

        // Get markers within expanded viewport
        const visibleMarkerData = [];
        for (const [id, data] of this.allMarkerData) {
            if (expandedBounds.contains([data.lat, data.lng])) {
                visibleMarkerData.push({ id, ...data });
            }
        }

        // Limit number of visible markers based on zoom level
        const maxVisible = this.getMaxVisibleMarkers(zoom);
        if (visibleMarkerData.length > maxVisible) {
            // Prioritize by user type (broadcaster > moderator > subscriber > user)
            visibleMarkerData.sort((a, b) => {
                const priorityA = this.getUserTypePriority(a.userType);
                const priorityB = this.getUserTypePriority(b.userType);
                return priorityB - priorityA;
            });
            visibleMarkerData.splice(maxVisible);
        }

        console.log(`Viewport update: ${visibleMarkerData.length} markers visible (zoom: ${zoom}, max: ${maxVisible}, maxZoom: ${this.getMaxZoom()})`);

        // Remove markers no longer in viewport
        for (const markerId of this.visibleMarkers) {
            if (!visibleMarkerData.find(m => m.id === markerId)) {
                if (this.removeMarkerFromMap(markerId)) {
                    this.visibleMarkers.delete(markerId);
                }
            }
        }

        // Add new markers in viewport - now with comprehensive duplicate protection
        for (const markerData of visibleMarkerData) {
            // Triple check: not visible, not already on map, not currently being added
            if (!this.visibleMarkers.has(markerData.id) && 
                !this.markers.has(markerData.id) && 
                !this.pendingMarkers.has(markerData.id)) {
                
                const success = await this.addMarkerToMap(markerData);
                if (success) {
                    this.visibleMarkers.add(markerData.id);
                } else {
                    // If addition failed, clean up pending state
                    this.pendingMarkers.delete(markerData.id);
                }
            }
        }
    }

    // Get maximum visible markers based on zoom level (adjusted for higher zoom levels)
    getMaxVisibleMarkers(zoom) {
        const maxZoom = this.getMaxZoom();

        // Adjust thresholds based on actual max zoom level
        switch (true) {
            case zoom <= 4: return 500;  // Everyone that can be loaded. Clusters keep the far views light.
            case zoom <= Math.min(5, maxZoom - 1): return 600;  // City view
            default: return 1000;        // Detailed view - more markers
        }
    }

    // Get user type priority for marker visibility
    getUserTypePriority(userType) {
        switch (userType?.toLowerCase()) {
            case 'broadcaster': return 4;
            case 'moderator': return 3;
            case 'subscriber':
            case 'vip': return 2;
            default: return 1;
        }
    }

    // Initialize continent-specific cluster groups to prevent cross-ocean clustering
    initializeClusterGroups() {
        // Use a single global cluster group instead of per-continent groups
        const clusterGroup = L.markerClusterGroup({
            maxClusterRadius: (zoom) => {
                const maxZoom = this.getMaxZoom();
                return 30;
            },
            spiderfyOnMaxZoom: true,
            showCoverageOnHover: false,
            zoomToBoundsOnClick: true,
            animate: true,
            animateAddingMarkers: false, // Disable for better performance with many markers
            disableClusteringAtZoom: Math.min(this.getMaxZoom() + 1, 7), // Disable clustering at max zoom + 1
            maxClusterSize: 100, // Limit cluster size for performance
            iconCreateFunction: (cluster) => {
                // Calculate total viewer count from all markers in cluster
                const markers = cluster.getAllChildMarkers();
                let totalViewers = 0;

                // OPTIMIZED: Use reverse lookup Map for O(1) performance instead of nested loop
                markers.forEach(marker => {
                    const markerId = this.markerToIdMap.get(marker);
                    if (markerId) {
                        const markerData = this.allMarkerData.get(markerId);
                        const viewerCount = markerData?.count || 1;
                        totalViewers += viewerCount;
                    } else {
                        // Fallback if marker data not found
                        totalViewers += 1;
                        console.warn('Cluster: Marker not found in reverse lookup, counting as 1');
                    }
                });

                console.log(`Cluster created with ${markers.length} location markers representing ${totalViewers} total viewers`);

                // Use totalViewers instead of childCount for display
                const childCount = totalViewers;

                // Define royal blue to dark purple gradient colors based on viewer count
                let backgroundColor, textColor;
                if (childCount < 10) {
                    backgroundColor = '#4169E1'; // Royal Blue
                    textColor = '#FFFFFF';
                } else if (childCount < 25) {
                    backgroundColor = '#6A5ACD'; // Slate Blue
                    textColor = '#FFFFFF';
                } else if (childCount < 50) {
                    backgroundColor = '#8A2BE2'; // Blue Violet
                    textColor = '#FFFFFF';
                } else if (childCount < 100) {
                    backgroundColor = '#9932CC'; // Dark Orchid
                    textColor = '#FFFFFF';
                } else {
                    backgroundColor = '#4B0082'; // Indigo (Dark Purple)
                    textColor = '#FFFFFF';
                }

                // Calculate icon size based on viewer count
                let iconSize;
                if (childCount < 10) {
                    iconSize = 30;
                } else if (childCount < 50) {
                    iconSize = 35;
                } else if (childCount < 100) {
                    iconSize = 40;
                } else {
                    iconSize = 45;
                }

                return new L.DivIcon({
                    html: `<div style="background-color: ${backgroundColor}; color: ${textColor}; width: ${iconSize}px; height: ${iconSize}px; border-radius: 50%; display: flex; align-items: center; justify-content: center; font-weight: bold; font-size: ${Math.max(10, iconSize * 0.3)}px; border: 2px solid rgba(255, 255, 255, 0.8); box-shadow: 0 2px 8px rgba(0, 0, 0, 0.3);"><span>${childCount}</span></div>`,
                    className: 'marker-cluster-custom',
                    iconSize: new L.Point(iconSize, iconSize)
                });
            }
        });

        // Add single global cluster group
        this.markerClusterGroups.set('GLO', clusterGroup);
        this.map.addLayer(clusterGroup);
    }

    // Add a marker to the map with count support (modified to support aggregation)
    async addMarker(id, lat, lng, userType, description, service, count = 1) {
        if (!this.map || this.markerClusterGroups.size === 0) {
            console.error('Map not initialized');
            return false;
        }

        try {
            // Validate coordinates
            if (Math.abs(lat) > 90 || Math.abs(lng) > 180) {
                console.warn(`Invalid coordinates for marker ${id}: ${lat}, ${lng}`);
                return false;
            }

            // Store marker data without immediately adding to map
            const markerData = {
                lat, lng, userType, description, service, count,
                continentCode: 'GLO' // Use global cluster group for all markers
            };

            this.allMarkerData.set(id, markerData);

            // Only add to map if it would be visible in current viewport AND not already visible
            if (this.map.getBounds().pad(0.1).contains([lat, lng]) && !this.visibleMarkers.has(id)) {
                await this.addMarkerToMap({ id, ...markerData });
                this.visibleMarkers.add(id);
            }

            console.log(`Stored marker ${id} at ${lat}, ${lng} for ${userType} (${service}) with count ${count}`);
            return true;
        } catch (error) {
            console.error(`Error adding marker ${id}:`, error);
            return false;
        }
    }

    // Internal method to add marker to the visible map (modified to support count)
    async addMarkerToMap(markerData) {
        const { id, lat, lng, userType, description, service, continentCode, count = 1 } = markerData;

        // Check if marker already exists or is being added to prevent duplicates
        if (this.markers.has(id) || this.pendingMarkers.has(id)) {
            console.log(`Marker ${id} already exists or is being added, skipping duplicate addition`);
            return true;
        }

        // Mark as pending to prevent concurrent additions
        this.pendingMarkers.add(id);

        try {
            const clusterGroup = this.markerClusterGroups.get(continentCode);
            if (!clusterGroup) {
                this.pendingMarkers.delete(id); // Clean up on error
                console.error(`No cluster group found for continent ${continentCode}`);
                return false;
            }

            const iconUrl = await this.getIconUrl(userType, service);
            const icon = this.createMarkerIcon(iconUrl, count, userType);

        const marker = L.marker([lat, lng], {
            icon: icon,
            title: description // Tooltip on hover
        });

        // Create rich popup content
        const popupContent = `
            <div style="font-family: 'Segoe UI', sans-serif; max-width: 200px;">
         <div style="font-weight: bold; color: #495057; margin-bottom: 8px; font-size: 1.1em;">${description}</div>
   ${count > 1 ? `<div style="margin-bottom: 4px;"><strong>Viewers:</strong> <span style="color: #dc3545;">${count}</span></div>` : ''}
   <div style="margin-bottom: 4px;"><strong>Type:</strong> <span style="color: #6c757d;">${userType}</span></div>
    <div style="margin-bottom: 4px;"><strong>Service:</strong> <span style="color: #007bff;">${service}</span></div>
      <div style="font-size: 0.85em; color: #868e96;">
       <strong>Coordinates:</strong><br>
    ${lat.toFixed(4)}, ${lng.toFixed(4)}<br>
        <strong>Continent:</strong> ${continentCode}
     </div>
      </div>
        `;

        marker.bindPopup(popupContent, {
            maxWidth: 250,
            className: 'custom-popup'
        });

        // Store marker reference with continent info
        this.markers.set(id, { marker, continentCode });

        // Maintain reverse lookup for O(1) cluster aggregation
        this.markerToIdMap.set(marker, id);

            // Add to appropriate continent cluster group
            clusterGroup.addLayer(marker);

            // Remove from pending now that it's successfully added
            this.pendingMarkers.delete(id);
            
            console.log(`Successfully added marker ${id} to map at ${lat}, ${lng}`);
            return true;
        } catch (error) {
            // Clean up pending state on error
            this.pendingMarkers.delete(id);
            console.error(`Error adding marker ${id}:`, error);
            return false;
        }
    }

    // Create marker icon with optional count badge
    createMarkerIcon(iconUrl, count, userType) {
        if (count <= 1) {
            // Standard icon without badge
            return L.icon({
                iconUrl: iconUrl,
                iconSize: [20, 20],
                iconAnchor: [10, 10],
                popupAnchor: [0, -10],
                className: `marker-${userType.toLowerCase()}`
            });
        } else {
            // Create custom icon with count badge
            const html = `
              <div style="position: relative; width: 24px; height: 24px;">
         <img src="${iconUrl}" style="width: 20px; height: 20px;" />
      <div style="
      position: absolute;
            top: -8px;
        right: -8px;
         background: #dc3545;
      color: white;
border-radius: 50%;
 width: 18px;
           height: 18px;
                    display: flex;
    align-items: center;
justify-content: center;
              font-size: 10px;
    font-weight: bold;
   border: 2px solid white;
   box-shadow: 0 2px 4px rgba(0,0,0,0.3);
   ">${count}</div>
              </div>
   `;

            return L.divIcon({
                html: html,
                iconSize: [24, 24],
                iconAnchor: [12, 12],
                popupAnchor: [0, -12],
                className: `marker-${userType.toLowerCase()}-aggregated`
            });
        }
    }

    // Get icon URL from C# component or use default
    async getIconUrl(userType, service) {
        // Try to get icon URL from C# callback first
        if (this.dotNetObjectRef) {
            try {
                const iconUrl = await this.dotNetObjectRef.invokeMethodAsync('GetIconUrl', userType, service);
                if (iconUrl) {
                    console.log(`Got icon URL from C#: ${iconUrl} for ${userType}/${service}`);
                    return iconUrl;
                } else {
                    return this.getDefaultIconUrl(userType, service);
                }
            } catch (error) {
                console.warn('Failed to get icon URL from C#, using JavaScript fallback:', error);
            }
        }

        // Fallback to JavaScript-side defaults if C# callback fails or returns null
        return this.getDefaultIconUrl(userType, service);
    }

    // Default icon URL logic (fallback when C# doesn't provide custom icons)
    getDefaultIconUrl(userType, service) {
        return "/_content/Fritz.Charlie.Components/img/pin.webp";
    }

    // Update an existing aggregated marker with new count and popup content
    async updateAggregatedMarker(id, count, popupContent) {
        if (!this.map) {
            console.error('Map not initialized');
            return false;
        }

        try {
            const markerInfo = this.markers.get(id);
            if (!markerInfo) {
                console.warn(`Marker ${id} not found for update`);
                return false;
            }

            const { marker, continentCode } = markerInfo;
            const markerData = this.allMarkerData.get(id);

            if (!markerData) {
                console.warn(`Marker data for ${id} not found`);
                return false;
            }

            // Update stored count
            markerData.count = count;
            this.allMarkerData.set(id, markerData);

            // Update the marker icon with new count
            const iconUrl = await this.getIconUrl(markerData.userType, markerData.service);
            const icon = this.createMarkerIcon(iconUrl, count, markerData.userType);
            marker.setIcon(icon);

            // Update popup content
            marker.setPopupContent(popupContent);

            // Refresh the cluster to update viewer counts in cluster icons
            const clusterGroup = this.markerClusterGroups.get(continentCode);
            if (clusterGroup) {
                // Remove and re-add the marker to force cluster refresh
                clusterGroup.removeLayer(marker);
                clusterGroup.addLayer(marker);

                // Force cluster icon refresh by triggering a view refresh
                clusterGroup.refreshClusters();
            }

            console.log(`Updated aggregated marker ${id} with count ${count} and refreshed cluster`);
            return true;
        } catch (error) {
            console.error(`Error updating aggregated marker ${id}:`, error);
            return false;
        }
    }

    // Show pin celebration with animation and modal
    async showPinCelebration(lat, lng, description, service, userType, duration) {
        if (!this.map || this.tourActive || this.celebrationActive) {
            console.log('Skipping celebration - tour active or celebration in progress');
            return;
        }

        this.celebrationActive = true;
        console.log(`Showing celebration for ${description} at ${lat}, ${lng}`);

        try {
            // Create confetti/fireworks effect at the location
            this.createCelebrationEffect(lat, lng);

            // Zoom to the location with animation
            const targetZoom = Math.min(8, this.getMaxZoom()); // Close-up view
            this.map.flyTo([lat, lng], targetZoom, {
                animate: true,
                duration: 1.5,
                easeLinearity: 0.25
            });

            // Wait for zoom animation to complete
            await this.sleep(1500);

            // Show modal overlay with location details
            this.showLocationModal(description, service, userType, lat, lng);

            // Auto-dismiss after duration
            this.celebrationTimeout = setTimeout(() => {
                this.dismissLocationModal();
                this.celebrationActive = false;
            }, duration);

        } catch (error) {
            console.error('Error in showPinCelebration:', error);
            this.celebrationActive = false;
        }
    }

    // Create visual celebration effect (confetti/fireworks)
    createCelebrationEffect(lat, lng) {
        const mapElement = document.getElementById(this.elementId);
        const point = this.map.latLngToContainerPoint([lat, lng]);

        // Create celebration container
        const celebrationContainer = document.createElement('div');
        celebrationContainer.className = 'pin-celebration-effect';
        celebrationContainer.style.cssText = `
  position: absolute;
      left: ${point.x}px;
    top: ${point.y}px;
 width: 100px;
    height: 100px;
    margin-left: -50px;
    margin-top: -50px;
            pointer-events: none;
            z-index: 2000;
        `;

        // Create multiple confetti particles
        for (let i = 0; i < 20; i++) {
            const confetti = document.createElement('div');
            const colors = ['#ff6b6b', '#4ecdc4', '#45b7d1', '#f7b731', '#5f27cd', '#00d2d3'];
            const color = colors[Math.floor(Math.random() * colors.length)];
            const angle = (Math.PI * 2 * i) / 20;
            const velocity = 50 + Math.random() * 50;
            const dx = Math.cos(angle) * velocity;
            const dy = Math.sin(angle) * velocity;

            confetti.style.cssText = `
  position: absolute;
   left: 50%;
top: 50%;
       width: 8px;
      height: 8px;
    background: ${color};
                border-radius: 50%;
                animation: confetti-burst 0.8s ease-out forwards;
        --dx: ${dx}px;
       --dy: ${dy}px;
      `;

            celebrationContainer.appendChild(confetti);
        }

        // Add pulsing ring effect
        const ring = document.createElement('div');
        ring.style.cssText = `
            position: absolute;
            left: 50%;
            top: 50%;
          width: 40px;
  height: 40px;
       margin-left: -20px;
            margin-top: -20px;
            border: 3px solid #ffd700;
          border-radius: 50%;
            animation: pulse-ring 0.8s ease-out forwards;
  `;
        celebrationContainer.appendChild(ring);

        mapElement.appendChild(celebrationContainer);

        // Remove after animation
        setTimeout(() => {
            celebrationContainer.remove();
        }, 1000);
    }

    // Show modal with location details
    showLocationModal(description, service, userType, lat, lng) {
        // Remove existing modal if present
        this.dismissLocationModal();

        const mapElement = document.getElementById(this.elementId);
        mapElement.style.position = 'relative';

        const modal = document.createElement('div');
        modal.id = `${this.elementId}-celebration-modal`;
        modal.className = 'pin-celebration-modal';
        // Set initial opacity for animation
        modal.style.opacity = '0';
        modal.style.transition = 'opacity 0.3s ease';

        // Service-specific styling (KEEP ORIGINAL COLORS)
        const serviceColor = service === 'YouTube' ? '#ff0000' : '#9146ff';
        const serviceIcon = service === 'YouTube' ? '▶️' : '📺';

        // Simple positioning: 50px to the right, centered vertically
        const modalLeft = 250;
        const modalTop = 20;
        
        console.log(`Modal positioning: modalLeft=${modalLeft}px, modalTop=${modalTop}px`);

        modal.innerHTML = `
      <div class="celebration-modal-content" style="position: absolute; left: ${modalLeft}px; top: ${modalTop}px; background: white; border-radius: 12px; box-shadow: 0 4px 20px rgba(0,0,0,0.3); padding: 0; min-width: 280px; max-width: 320px; z-index: 3000;">
  <div class="celebration-header" style="border-left: 4px solid ${serviceColor}; padding: 15px; background: linear-gradient(135deg, rgba(255,255,255,0.95) 0%, rgba(240,240,255,0.95) 100%); border-radius: 12px 12px 0 0;">
              <div class="celebration-icon" style="font-size: 32px; text-align: center; margin-bottom: 8px;">🎉</div>
                 <div class="celebration-title" style="font-size: 18px; font-weight: 700; text-align: center; color: #333;">New Viewer Location!</div>
     </div>
          <div class="celebration-body" style="padding: 15px;">
     <div class="celebration-location" style="display: flex; align-items: center; gap: 10px; margin-bottom: 15px; padding: 10px; background: rgba(0,123,255,0.05); border-radius: 8px;">
        <div class="location-icon" style="font-size: 24px;">📍</div>
        <div class="location-name" style="font-size: 16px; font-weight: 600; color: #333; flex: 1;">${description}</div>
        </div>
              <div class="celebration-details" style="display: flex; flex-direction: column; gap: 8px;">
            <div class="detail-item" style="display: flex; align-items: center; gap: 10px; padding: 6px; background: rgba(0,0,0,0.02); border-radius: 6px;">
   <span class="detail-icon" style="font-size: 20px;">${serviceIcon}</span>
    <span class="detail-text" style="color: #666; font-size: 14px;">${service}</span>
           </div>
       <div class="detail-item" style="display: flex; align-items: center; gap: 10px; padding: 6px; background: rgba(0,0,0,0.02); border-radius: 6px;">
             <span class="detail-icon" style="font-size: 20px;">👤</span>
          <span class="detail-text" style="color: #666; font-size: 14px;">${this.formatUserType(userType)}</span>
     </div>
       <div class="detail-item" style="display: flex; align-items: center; gap: 10px; padding: 6px; background: rgba(0,0,0,0.02); border-radius: 6px;">
  <span class="detail-icon" style="font-size: 20px;">🌍</span>
  <span class="detail-text" style="color: #666; font-size: 14px;">${lat.toFixed(2)}, ${lng.toFixed(2)}</span>
         </div>
             </div>
       </div>
       <div class="celebration-footer" style="padding: 15px; border-top: 1px solid rgba(0,0,0,0.1); background: rgba(0,0,0,0.02); border-radius: 0 0 12px 12px;">
      <button class="celebration-dismiss-btn" onclick="window.dismissCelebrationModal()" style="width: 100%; padding: 10px; background: linear-gradient(135deg, #667eea 0%, #764ba2 100%); color: white; border: none; border-radius: 8px; font-size: 14px; font-weight: 600; cursor: pointer; transition: transform 0.2s ease;">
        Got it! ✓
              </button>
         </div>
            </div>
        `;

        mapElement.appendChild(modal);

        // Force a reflow to ensure the initial opacity is applied before animation
        modal.offsetHeight;

        // Animate in
        setTimeout(() => {
            modal.style.opacity = '1';
        }, 50);

        // Store reference for dismissal
        window.dismissCelebrationModal = () => {
            this.dismissLocationModal();
            if (this.celebrationTimeout) {
                clearTimeout(this.celebrationTimeout);
                this.celebrationTimeout = null;
            }
            this.celebrationActive = false;
        };
    }

    // Dismiss location modal
    dismissLocationModal() {
        const modal = document.getElementById(`${this.elementId}-celebration-modal`);
        if (modal) {
            modal.style.opacity = '0';
            setTimeout(() => {
                modal.remove();
            }, 300);
        }
    }

    // Format user type for display
    formatUserType(userType) {
        const typeMap = {
            'broadcaster': '🎙️ Broadcaster',
            'moderator': '⚔️ Moderator',
            'subscriber': '⭐ Subscriber',
            'vip': '💎 VIP',
            'user': '👥 Viewer'
        };
        return typeMap[userType?.toLowerCase()] || '👥 Viewer';
    }

    // Notify C# of user navigation start
    notifyUserNavigationStart() {
        if (this.dotNetObjectRef && !this.tourActive) {
            clearTimeout(this.userNavigationTimeout);
            this.dotNetObjectRef.invokeMethodAsync('OnUserNavigationStart')
                .catch(err => console.warn('Failed to notify navigation start:', err));
        }
    }

    // Notify C# of user navigation end (with debounce)
    notifyUserNavigationEnd() {
        if (this.dotNetObjectRef && !this.tourActive) {
            clearTimeout(this.userNavigationTimeout);
            this.userNavigationTimeout = setTimeout(() => {
                this.dotNetObjectRef.invokeMethodAsync('OnUserNavigationEnd')
                    .catch(err => console.warn('Failed to notify navigation end:', err));
            }, 500);
        }
    }

    // Sleep utility for async operations
    sleep(ms) {
        return new Promise(resolve => setTimeout(resolve, ms));
    }

    // Internal method to remove marker from visible map
    removeMarkerFromMap(id) {
        const markerInfo = this.markers.get(id);
        if (markerInfo) {
            const { marker, continentCode } = markerInfo;
            const clusterGroup = this.markerClusterGroups.get(continentCode);

            if (clusterGroup) {
                clusterGroup.removeLayer(marker);
                this.markers.delete(id);

                // Clean up reverse lookup
                this.markerToIdMap.delete(marker);

                // Clean up pending state if exists
                this.pendingMarkers.delete(id);

                console.log(`Removed marker ${id} from map and cluster group ${continentCode}`);
                return true;
            }
        }
        
        // Clean up pending state even if marker wasn't found
        this.pendingMarkers.delete(id);
        console.log(`Marker ${id} not found for removal or already removed`);
        return false;
    }

    // Remove a marker from the map (modified to support viewport optimization and aggregation)
    removeMarker(id) {
        // Remove from data store
        this.allMarkerData.delete(id);

        // Remove from visible markers if it's currently visible
        if (this.visibleMarkers.has(id)) {
            this.removeMarkerFromMap(id);
            this.visibleMarkers.delete(id);
        }

        console.log(`Removed marker ${id}`);
        return true;
    }

    // Draw a trace path polyline on the map
    drawTracePath(coords) {
        if (!this.map) {
            console.error('Map not initialized');
            return;
        }
        try {
            // Remove existing trace polyline if present
            if (this.tracePolyline) {
                this.map.removeLayer(this.tracePolyline);
                this.tracePolyline = null;
            }

            this.tracePolyline = L.polyline(coords, {
                color: '#8A2BE2',
                weight: 2,
                dashArray: '8, 12',
                opacity: 0.8
            }).addTo(this.map);

            console.log(`Drew trace path with ${coords.length} points`);
        } catch (error) {
            console.error('Error drawing trace path:', error);
        }
    }

    // Clear all markers
    clearMarkers() {
        if (this.markerClusterGroups.size > 0) {
            this.markerClusterGroups.forEach(clusterGroup => {
                clusterGroup.clearLayers();
            });
            this.markers.clear();
            this.allMarkerData.clear();
            this.visibleMarkers.clear();
            this.pendingMarkers.clear(); // Clear pending markers too

            // Clear reverse lookup
            this.markerToIdMap.clear();

            console.log('Cleared all markers from all continents');
        }
    }

    // Fly a planned tour: { maxZoom, end: { lat, lng, zoom }, stops: [{ south, west, north, east, fly, look, title, detail, pins }], finale: { title, detail } }
    async startTour(plan) {
        if (!this.map || !plan?.stops?.length) {
            console.error('Cannot start tour: invalid parameters');
            this.notifyTourStatusChanged();
            return;
        }

        const run = ++this.tourRun;
        const over = () => run !== this.tourRun || !this.map;
        this.clearTour(true);
        this.tourActive = true;
        this.tourStops = plan.stops;
        this.tourEnd = plan.end;
        this.currentTourIndex = 0;

        // The usual pins are hidden, and each stop puts its own on the map. Stops are framed exactly, between the whole zoom levels.
        this.normalMaxZoom ??= this.map.getMaxZoom();
        this.map.setMaxZoom(plan.maxZoom);
        this.map.options.zoomSnap = 0;
        this.tourLayer = L.layerGroup().addTo(this.map);
        this.addTourStyles();
        const element = document.getElementById(this.elementId);
        element.classList.add('touring');
        const label = document.createElement('div');
        label.className = 'tour-label';
        element.appendChild(label);

        try {
            const icons = await this.getTourIcons(plan.stops);
            let last = null;
            for (const stop of plan.stops) {
                if (over()) return;
                this.currentTourIndex++;
                this.notifyTourStatusChanged();
                label.classList.remove('shown');
                this.tourLayer.eachLayer(layer => layer.unbindTooltip());

                const bounds = L.latLngBounds([stop.south, stop.west], [stop.north, stop.east]);
                const size = this.map.getSize();
                this.tourFlying = true;
                this.map.flyToBounds(bounds, {
                    paddingTopLeft: [size.x * .11, size.y * .16],
                    paddingBottomRight: [size.x * .11, size.y * .24],
                    maxZoom: plan.maxZoom,
                    duration: stop.fly,
                    easeLinearity: .25
                });
                const here = bounds.getCenter();
                if (last) L.polyline([last, here], { className: 'tour-trail', interactive: false }).addTo(this.tourLayer);
                last = here;
                await this.sleep(stop.fly * 1000);
                if (over()) return;
                this.tourFlying = false;

                this.showTourLabel(label, stop);
                this.popPins(stop.pins, icons, over);
                await this.sleep(stop.look * 1000);
            }
            if (over()) return;

            // Everyone at once, seen from far away
            this.tourLayer.eachLayer(layer => layer.unbindTooltip());
            label.classList.remove('shown');
            this.tourFlying = true;
            this.flyToTourEnd();
            await this.sleep(3000);
            if (over()) return;
            this.showTourLabel(label, plan.finale);
            await this.sleep(6000);
            if (over()) return;
            this.tourRun++;
            this.clearTour();
        } catch (error) {
            console.error('The tour ended early:', error);
            if (over()) return;
            this.tourRun++;
            this.clearTour();
        }
        this.tourActive = false;
        this.notifyTourStatusChanged();
    }

    // Stop the tour and return to the view of the world: in a flight, or at once with jump, for a map that is out of sight
    stopTour(jump = false) {
        if (jump && this.normalMaxZoom !== null) {
            this.tourRun++;
            this.tourActive = false;
            this.map.stop();
            this.map.setView([this.tourEnd.lat, this.tourEnd.lng], this.tourEnd.zoom, { animate: false });
            this.clearTour();
            this.notifyTourStatusChanged();
            return;
        }
        if (!this.tourActive) return;

        const run = ++this.tourRun;
        this.tourActive = false;
        this.flyToTourEnd();
        document.querySelector(`#${this.elementId} .tour-label`)?.classList.remove('shown');

        // The zoom limits go back once the map has landed, or Leaflet would jump there
        setTimeout(() => {
            if (run === this.tourRun && this.map) this.clearTour();
        }, 3100);
        this.notifyTourStatusChanged();
    }

    flyToTourEnd() {
        this.map.flyTo([this.tourEnd.lat, this.tourEnd.lng], this.tourEnd.zoom, { duration: 3, easeLinearity: .25 });
    }

    // Take everything the tour put on the map away again. The zoom limits stay when another tour follows, or the map would jump.
    clearTour(keepLimits = false) {
        this.tourFlying = false;
        this.tourLayer?.remove();
        this.tourLayer = null;
        const element = document.getElementById(this.elementId);
        element?.classList.remove('touring');
        element?.querySelectorAll('.tour-label').forEach(label => label.remove());
        if (keepLimits || this.normalMaxZoom === null) return;
        this.map.options.zoomSnap = 1;
        this.map.setMaxZoom(this.normalMaxZoom);
        this.normalMaxZoom = null;
    }

    // One picture address for each kind of viewer on the tour
    async getTourIcons(stops) {
        const icons = new Map();
        for (const { userType, service } of stops.flatMap(stop => stop.pins)) {
            const key = `${userType}/${service}`;
            if (!icons.has(key)) icons.set(key, await this.getIconUrl(userType, service));
        }
        return icons;
    }

    // Drop the pins of a stop onto the map one after the other, and name the first few places
    popPins(pins, icons, over) {
        const step = Math.min(110, 1500 / pins.length);
        const named = [];
        pins.forEach((pin, i) => setTimeout(() => {
            if (over()) return;
            const url = icons.get(`${pin.userType}/${pin.service}`);
            const icon = pin.count > 1 ? this.createMarkerIcon(url, pin.count, pin.userType) : L.divIcon({
                html: `<div style="width: 24px; height: 24px;"><img src="${url}" alt="" style="width: 24px; height: 24px;" /></div>`,
                iconSize: [24, 24],
                className: 'tour-viewer' // Without a class of its own, Leaflet draws a white box
            });
            icon.options.className += ' tour-pin';
            const marker = L.marker([pin.lat, pin.lng], { icon, interactive: false }).addTo(this.tourLayer);

            // Names that would cover each other are left off
            const at = this.map.latLngToContainerPoint([pin.lat, pin.lng]);
            if (named.length === 4 || named.some(n => Math.abs(n.x - at.x) < 170 && Math.abs(n.y - at.y) < 50)) return;
            named.push(at);
            const name = document.createElement('span');
            name.textContent = pin.place;
            marker.bindTooltip(name, { permanent: true, direction: 'top', offset: [0, -14], className: 'tour-name' });
        }, i * step));
    }

    showTourLabel(label, { title, detail }) {
        const heading = document.createElement('strong');
        heading.textContent = title;
        const line = document.createElement('span');
        line.textContent = detail;
        label.replaceChildren(heading, line);
        label.classList.add('shown');
    }

    // A page can restyle the tour with the --tour-* variables on the map or anything around it
    addTourStyles() {
        if (document.getElementById('chatter-map-tour-styles')) return;
        const style = document.createElement('style');
        style.id = 'chatter-map-tour-styles';
        style.textContent = `
            .touring .leaflet-marker-pane > :not(.tour-pin) { visibility: hidden; }
            .tour-label { position: absolute; left: var(--tour-left, 24px); bottom: 28px; z-index: 1000; box-sizing: border-box; max-width: 70%; padding: .6em 1.1em .7em; border-left: .3em solid var(--tour-accent, #6ee7a0);
                border-radius: .5em; background: var(--tour-background, rgba(16, 38, 28, .94)); color: var(--tour-color, #fff); font-family: var(--tour-font, 'Segoe UI', sans-serif); font-size: var(--tour-size, 20px);
                line-height: 1.3; opacity: 0; transform: translateY(16px); transition: opacity .3s, transform .3s; pointer-events: none; }
            .tour-label.shown { opacity: 1; transform: none; }
            .tour-label strong { display: block; font-size: 1.35em; }
            .tour-trail { stroke: var(--tour-trail, #e2574c); stroke-width: var(--tour-trail-width, 4px); stroke-dasharray: 9 11; stroke-opacity: .85; }
            .tour-pin > div { animation: tour-pin-pop .5s cubic-bezier(.3, 1.8, .5, 1) both; }
            .leaflet-tooltip.tour-name { padding: .25em .6em; border: 0; background: var(--tour-name-background, #fff); color: var(--tour-name-color, #222); font: 600 var(--tour-name-size, 15px) var(--tour-font, 'Segoe UI', sans-serif); }
            .leaflet-tooltip.tour-name::before { border-top-color: var(--tour-name-background, #fff); }
            @keyframes tour-pin-pop { from { scale: 0; } }`;
        document.head.appendChild(style);
    }

    // Notify C# component of tour status changes
    notifyTourStatusChanged() {
        if (this.dotNetObjectRef) {
            try {
                this.dotNetObjectRef.invokeMethodAsync('OnTourStatusChanged',
                    this.tourActive,
                    this.currentTourIndex,
                    this.tourStops.length);
                console.log(`Notified C# of tour status: active=${this.tourActive}, index=${this.currentTourIndex}, total=${this.tourStops.length}`);
            } catch (error) {
                console.error('Error notifying C# of tour status change:', error);
            }
        } else {
            console.warn('No .NET object reference available for tour status notification');
        }
    }

    // Get current tour status
    getTourStatus() {
        const status = {
            active: this.tourActive,
            currentIndex: this.currentTourIndex,
            totalLocations: this.tourStops.length
        };
        return status;
    }

    // Set the .NET object reference for callbacks
    setDotNetReference(dotNetObjectRef) {
        this.dotNetObjectRef = dotNetObjectRef;
        console.log('DotNet object reference set for callbacks');
    }

    // Dispose of map resources
    dispose() {
        console.log('Disposing map resources');

        this.tourRun++;

        if (this.celebrationTimeout) {
            clearTimeout(this.celebrationTimeout);
            this.celebrationTimeout = null;
        }

        if (this.userNavigationTimeout) {
            clearTimeout(this.userNavigationTimeout);
            this.userNavigationTimeout = null;
        }

        if (this.viewportUpdateThrottle) {
            clearTimeout(this.viewportUpdateThrottle);
            this.viewportUpdateThrottle = null;
        }

        this.dismissLocationModal();

        if (this.map) {
            this.map.remove();
            this.map = null;
        }

        this.markers.clear();
        this.allMarkerData.clear();
        this.visibleMarkers.clear();
        this.pendingMarkers.clear();
        this.markerClusterGroups.clear();

        // Clear reverse lookup
        this.markerToIdMap.clear();

        this.tourStops = [];
        this.tourActive = false;
        this.currentTourIndex = 0;
        this.celebrationActive = false;
    }
}

// Component instance manager
let mapInstance = null;
let pendingDotNetRef = null; // Store DotNet reference if set before map initialization

// Exported functions for .NET interop
export function initializeMap(elementId, height, width, lat, lng, zoom, maxZoom = 6) {
    console.log(`Initializing map for element ${elementId} with max zoom: ${maxZoom}`);

    if (mapInstance) {
        mapInstance.dispose();
    }

    mapInstance = new ChatterMapManager();
    const success = mapInstance.initializeMap(elementId, height, width, lat, lng, zoom, maxZoom);

    // If there was a pending DotNet reference, set it now
    if (success && pendingDotNetRef) {
        mapInstance.setDotNetReference(pendingDotNetRef);
        pendingDotNetRef = null;
    }

    return success;
}

export function addMarker(id, lat, lng, userType, description, service, count = 1) {
    if (mapInstance) {
        return mapInstance.addMarker(id, lat, lng, userType, description, service, count);
    }
    console.error('Map instance not initialized');
    return false;
}

export function updateAggregatedMarker(id, count, popupContent) {
    if (mapInstance) {
        return mapInstance.updateAggregatedMarker(id, count, popupContent);
    }
    console.error('Map instance not initialized');
    return false;
}

export function removeMarker(id) {
    if (mapInstance) {
        return mapInstance.removeMarker(id);
    }
    return false;
}

export function clearMarkers() {
    if (mapInstance) {
        mapInstance.clearMarkers();
    }
}

export function zoomToLocation(lat, lng, zoom) {
    if (mapInstance) {
        mapInstance.zoomToLocation(lat, lng, zoom);
    }
}

export function getMaxZoom() {
    if (mapInstance) {
        return mapInstance.getMaxZoom();
    }
    return 6; // Default value
}

export function setMaxZoom(maxZoom) {
    if (mapInstance) {
        return mapInstance.setMaxZoom(maxZoom);
    }
    return false;
}

export function startTour(plan) {
    // Not returned: the page would otherwise wait for the whole tour
    mapInstance?.startTour(plan);
}

export function stopTour(jump) {
    if (mapInstance) {
        mapInstance.stopTour(jump);
    }
}

export function getTourStatus() {
    if (mapInstance) {
        return mapInstance.getTourStatus();
    }
    return { active: false, currentIndex: 0, totalLocations: 0 };
}

export function setDotNetReference(dotNetObjectRef) {
    if (mapInstance) {
        mapInstance.setDotNetReference(dotNetObjectRef);
    } else {
        // Store reference to set later when map is initialized
        pendingDotNetRef = dotNetObjectRef;
        console.log('DotNet reference stored, will be set when map initializes');
    }
}

export function invalidateSize() {
    if (mapInstance) {
        mapInstance.invalidateSize();
    }
}

export function dispose() {
    if (mapInstance) {
        mapInstance.dispose();
        mapInstance = null;
    }
}

// NEW: Export showPinCelebration function
export function showPinCelebration(lat, lng, description, service, userType, duration) {
    if (mapInstance) {
        return mapInstance.showPinCelebration(lat, lng, description, service, userType, duration);
    }
    console.error('Map instance not initialized');
    return Promise.resolve();
}

export function drawTracePath(coords) {
    if (mapInstance) {
        mapInstance.drawTracePath(coords);
    } else {
        console.error('Map instance not initialized');
    }
}
