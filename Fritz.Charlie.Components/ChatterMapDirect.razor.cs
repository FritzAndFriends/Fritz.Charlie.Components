using Fritz.Charlie.Common;
using Fritz.Charlie.Components.Map;
using Fritz.Charlie.Components.Models;
using Fritz.Charlie.Components.Services;
using Microsoft.Extensions.Logging;

namespace Fritz.Charlie.Components;

public partial class ChatterMapDirect : ComponentBase, IAsyncDisposable
{
    // Changes with every build, so a browser such as OBS's never runs an old copy of the script against new code
    private static readonly string ScriptAddress = $"./_content/Fritz.Charlie.Components/chattermap.js?v={typeof(ChatterMapDirect).Module.ModuleVersionId:N}";

    [Parameter] public int Height { get; set; } = 640;
    [Parameter] public string Width { get; set; } = "100%";
    [Parameter] public bool TestMode { get; set; } = false;
    [Parameter] public EventCallback OnMapInitialized { get; set; }
    [Parameter] public EventCallback<string> OnError { get; set; }
    [Parameter] public EventCallback<string> OnTestMessage { get; set; }
    [Parameter] public MapZoomLevel InitialZoom { get; set; } = MapZoomLevel.CountryView;
    /// <summary>Where the map is centered when it opens. The default is the middle of the United States.</summary>
    [Parameter] public double InitialLatitude { get; set; } = 39.8283;
    /// <inheritdoc cref="InitialLatitude"/>
    [Parameter] public double InitialLongitude { get; set; } = -98.5795;
    [Parameter] public int MaxZoom { get; set; } = 6;
    [Parameter] public EventCallback<ViewerLocationEvent> OnLocationPlotted { get; set; }
    [Parameter] public EventCallback<Guid> OnLocationRemoved { get; set; }
    [Parameter] public IEnumerable<ViewerLocationEvent>? InitialLocations { get; set; }
    [Inject] public IViewerLocationService ViewerLocationService { get; set; } = null!;
    [Inject] public IJSRuntime JSRuntime { get; set; } = null!;
    [Inject] public MapTourService TourService { get; set; } = null!;
    private IJSObjectReference? mapModule;
    private bool mapInitialized = false;
    private string mapElementId = $"chatter-map-{Guid.NewGuid():N}";
    private string TestMessage { get; set; } = string.Empty;
    private string TestResult { get; set; } = string.Empty;

    [Parameter] public bool ShowTourControls { get; set; } = true;
    public bool IsTourActive { get; private set; } = false;
    public Dictionary<Guid, ViewerLocationEvent> TourLocations { get; } = new();
    private readonly Queue<ViewerLocationEvent> PendingLocationQueue = new();
    private object? CurrentTourStatus { get; set; }
    private ViewerLocationEvent? CurrentTourLocation { get; set; }
    private DotNetObjectReference<ChatterMapDirect>? dotNetObjectRef;
    private TourPlan? tourPlan;
    private bool tourRunning; // A tour, and not a pin announcement, is what IsTourActive stands for
    private int tourRequest; // Goes up with each start and stop, so a start that is still waiting for names can tell it was canceled

    /// <summary>Names the stops of a tour, given the viewers at each one. Without it, or if it fails, a stop is named after one of its viewers' places.</summary>
    [Parameter] public Func<IReadOnlyList<IReadOnlyList<ViewerLocationEvent>>, Task<IReadOnlyList<string>>>? OnTourNamesRequested { get; set; }

    /// <summary>Raised with true when a tour starts and false when it ends.</summary>
    [Parameter] public EventCallback<bool> OnTourActiveChanged { get; set; }

    /// <summary>How far the tour may zoom in, whatever the map allows the rest of the time.</summary>
    [Parameter] public int TourMaxZoom { get; set; } = 7;

    /// <summary>The view of the world that a tour ends on.</summary>
    [Parameter] public double TourEndLatitude { get; set; } = 15;
    /// <inheritdoc cref="TourEndLatitude"/>
    [Parameter] public double TourEndLongitude { get; set; } = -30;
    /// <inheritdoc cref="TourEndLatitude"/>
    [Parameter] public MapZoomLevel TourEndZoom { get; set; } = MapZoomLevel.ContinentalView;

    // NEW: Aggregation structures
    private readonly Dictionary<(double lat, double lng), AggregateLocation> aggregatedMarkers = new();
    private readonly Dictionary<Guid, (double lat, double lng)> locationKeyIndex = new();
    private readonly Dictionary<string, ViewerLocationEvent> userLocationIndex = new(); // Track locations by UserId

    // NEW: Pin Announcement features
    [Parameter] public bool EnablePinAnnouncements { get; set; } = false;
    [Parameter] public int AnnouncementDurationMs { get; set; } = 5000;
    [Parameter] public EventCallback<ViewerLocationEvent> OnPinAnnounced { get; set; }

    private readonly Queue<ViewerLocationEvent> announcementQueue = new();
    private bool isAnnouncementActive = false;
    private bool isUserNavigating = false;
    private Timer? navigationDebounceTimer;
    private ViewerLocationEvent? currentAnnouncedLocation;
    private bool initialLoadComplete = false; // Track if initial load is done

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            try
            {
                ViewerLocationService.LocationPlotted += OnNewLocationFromService;
                ViewerLocationService.LocationRemoved += OnLocationRemovedFromService;

                mapModule = await JSRuntime.InvokeAsync<IJSObjectReference>("import",
                ScriptAddress);

                await mapModule.InvokeVoidAsync("initializeMap", mapElementId, Height, Width, InitialLatitude, InitialLongitude, (int)InitialZoom, MaxZoom);
                mapInitialized = true;

                dotNetObjectRef = DotNetObjectReference.Create(this);
                await mapModule.InvokeVoidAsync("setDotNetReference", dotNetObjectRef);

                // Load InitialLocations parameter first (if any)
                if (InitialLocations != null)
                {
                    await LoadMarkersAsync(InitialLocations);
                }

                // Call parent's initialization callback to load persisted/feature locations
                // This happens BEFORE marking initial load complete to prevent announcements
                await OnMapInitialized.InvokeAsync();

                // NOW mark initial load as complete - any NEW markers after this point will trigger announcements
                initialLoadComplete = true;
            }
            catch (Exception ex)
            {
                await OnError.InvokeAsync($"Error initializing map: {ex.Message}");
            }
        }
    }

    private async Task PlotLocation(ViewerLocationEvent location)
    {
        if (!IsValidLocation(location) || !mapInitialized || mapModule == null) return;

        try
        {
            // During tour, queue instead of immediate plot
            if (IsTourActive)
            {
                PendingLocationQueue.Enqueue(location);
                await InvokeAsync(StateHasChanged);
                return;
            }

            // Check if this user already has a location plotted (prevent duplicates by UserId)
            if (!string.IsNullOrEmpty(location.UserId) && userLocationIndex.ContainsKey(location.UserId))
            {
                Console.WriteLine($"User {location.UserId} already has a location plotted. Ignoring duplicate plot attempt.");
                return;
            }

            // Fallback: Check if this exact location ID is already plotted (for locations without UserId)
            if (locationKeyIndex.ContainsKey(location.Id))
            {
                Console.WriteLine($"Skipping duplicate location {location.Id}");
                return;
            }

            // Use the internal plotting method to do the actual work
            await PlotLocationInternal(location);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR plotting location {location.Id}: {ex.Message}");
        }
    }

    private async Task PlotLocationInternal(ViewerLocationEvent location)
    {
        if (!mapInitialized || mapModule == null) return;
        
        // This is the core plotting logic without the user deduplication check
        // to avoid infinite recursion when called from UpdateUserLocation
        
        // Aggregation key – 4 decimal places is ~11m resolution
        var key = (lat: Math.Round((double)location.Latitude, 4), lng: Math.Round((double)location.Longitude, 4));

        bool isNewMarker = !aggregatedMarkers.ContainsKey(key);

        if (aggregatedMarkers.TryGetValue(key, out var aggregate))
        {
            // Add to existing aggregate
            aggregate.Locations.Add(location);
            locationKeyIndex[location.Id] = key;

            // Track by UserId for deduplication
            if (!string.IsNullOrEmpty(location.UserId))
            {
                userLocationIndex[location.UserId] = location;
            }

            // Update TourLocations with the new location
            if (!TourLocations.ContainsKey(location.Id))
            {
                TourLocations.Add(location.Id, location);
            }

            // Update marker (count + popup content)
            var popupContent = BuildAggregatedPopupContent(aggregate);
            await mapModule.InvokeVoidAsync("updateAggregatedMarker",
              aggregate.MarkerId,
                    aggregate.Locations.Count,
                   popupContent);

            await OnLocationPlotted.InvokeAsync(location);
        }
        else
        {
            // Create new marker
            var markerId = location.Id.ToString();
            var description = Truncate(location.LocationDescription, 100);
            await mapModule.InvokeVoidAsync("addMarker",
               markerId,
                  Math.Round((double)location.Latitude, 6),
                Math.Round((double)location.Longitude, 6),
                location.UserType,
             description,
                   location.Service == "YouTube" ? "YouTube" : "Twitch",
             1); // initial count

            var newAggregate = new AggregateLocation(markerId, key.lat, key.lng);
            newAggregate.Locations.Add(location);
            aggregatedMarkers[key] = newAggregate;
            locationKeyIndex[location.Id] = key;

            // Track by UserId for deduplication
            if (!string.IsNullOrEmpty(location.UserId))
            {
                userLocationIndex[location.UserId] = location;
            }

            // Add to TourLocations
            if (!TourLocations.ContainsKey(location.Id))
            {
                TourLocations.Add(location.Id, location);
            }

            await OnLocationPlotted.InvokeAsync(location);
        }

        // NEW: Queue announcement for new markers if feature is enabled
        if (EnablePinAnnouncements && isNewMarker)
        {
            QueuePinAnnouncement(location);
        }
    }

    // NEW: Queue a pin announcement
    private void QueuePinAnnouncement(ViewerLocationEvent location)
    {
        // Don't queue if initial load hasn't completed yet
        if (!initialLoadComplete)
        {
            Console.WriteLine($"Skipping announcement for {location.LocationDescription} (initial load not complete)");
            return;
        }

        // Don't queue if tour is active or user is navigating
        if (IsTourActive || isUserNavigating)
        {
            Console.WriteLine($"Skipping announcement for {location.LocationDescription} (tour active: {IsTourActive}, user navigating: {isUserNavigating})");
            return;
        }

        announcementQueue.Enqueue(location);
        Console.WriteLine($"Queued announcement for {location.LocationDescription}. Queue size: {announcementQueue.Count}");

        // Process queue if not already active
        if (!isAnnouncementActive)
        {
            _ = ProcessAnnouncementQueueAsync();
        }
    }

    // NEW: Process the announcement queue
    private async Task ProcessAnnouncementQueueAsync()
    {
        while (announcementQueue.Count > 0 && !IsTourActive && !isUserNavigating)
        {
            isAnnouncementActive = true;
						IsTourActive = true;
            var location = announcementQueue.Dequeue();
            currentAnnouncedLocation = location;

            Console.WriteLine($"Processing announcement for {location.LocationDescription}");

            try
            {
                await ShowPinAnnouncementAsync(location);
                await OnPinAnnounced.InvokeAsync(location);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error showing pin announcement: {ex.Message}");
            }

            currentAnnouncedLocation = null;
            await InvokeAsync(StateHasChanged);

            // Wait for announcement duration
            await Task.Delay(AnnouncementDurationMs);
        }

        isAnnouncementActive = false;
				IsTourActive = tourRunning;
				await InvokeAsync(StateHasChanged);
				
    }

    // NEW: Show pin announcement with celebration
    private async Task ShowPinAnnouncementAsync(ViewerLocationEvent location)
    {
        if (mapModule == null) return;

        try
        {
            await mapModule.InvokeVoidAsync("showPinCelebration",
              Math.Round((double)location.Latitude, 6),
                           Math.Round((double)location.Longitude, 6),
                   location.LocationDescription,
           location.Service,
                  location.UserType,
                           AnnouncementDurationMs);

            Console.WriteLine($"Showing celebration for {location.LocationDescription}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error in ShowPinAnnouncementAsync: {ex.Message}");
        }
    }

    // NEW: Handle user navigation detection from JavaScript
    [JSInvokable]
    public Task OnUserNavigationStart()
    {
        isUserNavigating = true;
        Console.WriteLine("User navigation started - pausing announcements");

        // Reset debounce timer
        navigationDebounceTimer?.Dispose();
        navigationDebounceTimer = null;

        return Task.CompletedTask;
    }

    // NEW: Handle user navigation end with debounce
    [JSInvokable]
    public Task OnUserNavigationEnd()
    {
        Console.WriteLine("User navigation ended - debouncing...");

        // Debounce navigation end to avoid rapid start/stop
        navigationDebounceTimer?.Dispose();
        navigationDebounceTimer = new Timer(_ =>
        {
            isUserNavigating = false;
            Console.WriteLine("User navigation debounce complete - resuming announcements");

            // Resume announcement queue processing if there are pending announcements
            if (announcementQueue.Count > 0 && !isAnnouncementActive && !IsTourActive)
            {
                _ = ProcessAnnouncementQueueAsync();
            }
        }, null, 2000, Timeout.Infinite); // 2 second debounce

        return Task.CompletedTask;
    }

    /// <summary>Flies past everyone on the map and ends on a view of the whole world. A tour that is already running starts over.</summary>
    public async Task StartTourAsync()
    {
        if (!mapInitialized || mapModule == null || TourLocations.Count == 0) return;
        if (tourRunning) await StopTourAsync();

        var request = ++tourRequest;
        try
        {
            // Clear announcement queue when tour starts
            announcementQueue.Clear();
            isAnnouncementActive = false;
            currentAnnouncedLocation = null;

            var plan = TourService.PlanTour(TourLocations.Values, InitialLatitude, InitialLongitude);
            if (plan.Stops.Count == 0) return;

            await SetTourRunningAsync(true);
            await NameStopsAsync(plan);
            if (request != tourRequest) return;

            tourPlan = plan;
            await mapModule.InvokeVoidAsync("startTour", CreateTourScript(plan));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR starting tour: {ex.Message}");
            if (request == tourRequest) await StopTourAsync();
        }
    }

    /// <summary>Ends the tour, if one is running, and returns to the view of the whole world.</summary>
    /// <param name="jump">Goes there at once instead of flying, for a map that is out of sight.</param>
    public async Task StopTourAsync(bool jump = false)
    {
        if (!mapInitialized || mapModule == null) return;

        tourRequest++;
        await SetTourRunningAsync(false);
        await mapModule.InvokeVoidAsync("stopTour", jump);
        await ProcessPendingLocations();

        // Resume announcement processing if queue has items
        if (announcementQueue.Count > 0 && !isAnnouncementActive && !isUserNavigating)
        {
            _ = ProcessAnnouncementQueueAsync();
        }

        StateHasChanged();
    }

    private async Task SetTourRunningAsync(bool running)
    {
        IsTourActive = running;
        if (!running) CurrentTourLocation = null;
        if (tourRunning != running)
        {
            tourRunning = running;
            await OnTourActiveChanged.InvokeAsync(running);
        }
        StateHasChanged();
    }

    private async Task NameStopsAsync(TourPlan plan)
    {
        if (OnTourNamesRequested == null) return;
        try
        {
            var names = await OnTourNamesRequested(plan.Stops.Select(s => s.Locations).ToList());
            foreach (var (stop, name) in plan.Stops.Zip(names))
            {
                if (!string.IsNullOrWhiteSpace(name)) stop.Name = MapTourService.PlaceName(name);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Tour stops keep their own names: {ex.Message}");
        }
    }

    private object CreateTourScript(TourPlan plan) => new
    {
        maxZoom = TourMaxZoom,
        end = new { lat = TourEndLatitude, lng = TourEndLongitude, zoom = (int)TourEndZoom },
        stops = plan.Stops.Select((stop, i) =>
        {
            var places = PlaceNames(stop.Locations);
            var others = places.Where(p => p != stop.Name).ToList();
            var viewers = stop.Locations.Count == 1 ? "1 viewer" : $"{stop.Locations.Count} viewers";
            return new
            {
                stop.South, stop.West, stop.North, stop.East,
                fly = stop.FlySeconds,
                look = stop.LookSeconds,
                title = stop.Name,
                detail = others.Count == 0 ? viewers : $"{viewers}: {string.Join(" · ", others.Take(3).Select(p => Truncate(p, 30)))}{(others.Count > 3 ? " and more" : "")}",
                pins = stop.Locations.GroupBy(l => (l.Latitude, l.Longitude)).Select(g => new
                {
                    lat = g.Key.Latitude, lng = g.Key.Longitude, count = g.Count(), userType = g.First().UserType,
                    service = g.First().Service == "YouTube" ? "YouTube" : "Twitch",
                    place = Truncate(MapTourService.PlaceName(g.First().LocationDescription), 30)
                }).ToArray()
            };
        }).ToArray(),
        finale = new
        {
            title = $"{(plan.ViewerCount == 1 ? "1 viewer" : $"{plan.ViewerCount} viewers")}, {plan.DistanceKm:N0} km ({plan.DistanceKm * .621371:N0} miles)",
            detail = plan.RollCall.Count == 0 ? "Thanks for watching from everywhere"
                : $"Also with us: {string.Join(" · ", PlaceNames(plan.RollCall).Take(8).Select(p => Truncate(p, 30)))}"
        }
    };

    private static List<string> PlaceNames(IEnumerable<ViewerLocationEvent> locations) =>
        locations.Select(l => MapTourService.PlaceName(l.LocationDescription)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private async Task ProcessPendingLocations()
    {
        while (PendingLocationQueue.TryDequeue(out var location))
        {
            await PlotLocation(location);
        }
    }

    [JSInvokable]
    public async Task OnTourStatusChanged(bool isActive, int currentIndex, int totalLocations)
    {
        try
        {
            if (isActive)
            {
                if (tourPlan != null && currentIndex > 0 && currentIndex <= tourPlan.Stops.Count)
                {
                    var stop = tourPlan.Stops[currentIndex - 1];
                    CurrentTourLocation = new ViewerLocationEvent((decimal)stop.CenterLatitude, (decimal)stop.CenterLongitude, stop.Name) { Id = Guid.NewGuid() };
                }
                await InvokeAsync(StateHasChanged);
            }
            else if (tourRunning)
            {
                // The tour reached its end, or someone took hold of the map
                tourRequest++;
                await SetTourRunningAsync(false);
                await ProcessPendingLocations();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR in OnTourStatusChanged: {ex.Message}");
        }
    }

    private bool IsValidLocation(ViewerLocationEvent location)
    {
        if (location.Equals(ViewerLocationEvent.Unknown)) return false;
        if (location.Latitude == 0 && location.Longitude == 0) return false;
        if (Math.Abs((double)location.Latitude) < 1.0 && Math.Abs((double)location.Longitude) < 1.0) return false;
        if (Math.Abs((double)location.Latitude) > 90 || Math.Abs((double)location.Longitude) > 180) return false;
        return true;
    }

    // AggregateLocation helper class for marker aggregation
    private class AggregateLocation
    {
        public string MarkerId { get; }
        public double Lat { get; }
        public double Lng { get; }
        public List<ViewerLocationEvent> Locations { get; }

        public AggregateLocation(string markerId, double lat, double lng)
        {
            MarkerId = markerId;
            Lat = lat;
            Lng = lng;
            Locations = new List<ViewerLocationEvent>();
        }
    }

    public async Task AddMarkerAsync(ViewerLocationEvent location)
    {
        await PlotLocation(location);
        await InvokeAsync(StateHasChanged);
    }

    public async Task ClearAllMarkersAsync()
    {
        if (!mapInitialized || mapModule == null) return;

        try
        {
            await mapModule.InvokeVoidAsync("clearMarkers");
            TourLocations.Clear();
            PendingLocationQueue.Clear();
            aggregatedMarkers.Clear();
            locationKeyIndex.Clear();
            userLocationIndex.Clear();
            Console.WriteLine("Cleared all markers");
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error clearing markers: {ex.Message}");
        }
    }

    public int GetMarkerCount() => aggregatedMarkers.Sum(a => a.Value.Locations.Count);

    public async Task RemoveMarkerAsync(Guid locationId) => await RemoveLocation(locationId);

    public async Task LoadMarkersAsync(IEnumerable<ViewerLocationEvent> locations)
    {
        if (!mapInitialized || mapModule == null) return;

        try
        {
            var validLocations = locations.Where(IsValidLocation).ToList();

            if (validLocations.Count > 500)
            {
                validLocations = validLocations.Take(500).ToList();
            }

            foreach (var location in validLocations)
            {
                await PlotLocation(location);
            }
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR loading locations: {ex.Message}");
        }
    }

    public async Task ZoomToLocationAsync(double latitude, double longitude, MapZoomLevel zoomLevel = MapZoomLevel.StateView)
    {
        if (!mapInitialized || mapModule == null) return;
        try
        {
            await mapModule.InvokeVoidAsync("zoomToLocation", latitude, longitude, (int)zoomLevel);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error zooming to location: {ex.Message}");
        }
    }

    public async Task SetZoomLevelAsync(MapZoomLevel zoomLevel)
    {
        if (!mapInitialized || mapModule == null) return;
        try
        {
            await mapModule.InvokeVoidAsync("setZoom", (int)zoomLevel);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error setting zoom level: {ex.Message}");
        }
    }

    public async Task<int> GetMaxZoomAsync()
    {
        if (!mapInitialized || mapModule == null) return MaxZoom;
        try
        {
            return await mapModule.InvokeAsync<int>("getMaxZoom");
        }
        catch
        {
            return MaxZoom;
        }
    }

    public async Task<bool> SetMaxZoomAsync(int maxZoom)
    {
        if (!mapInitialized || mapModule == null) return false;
        try
        {
            var result = await mapModule.InvokeAsync<bool>("setMaxZoom", maxZoom);
            if (result) MaxZoom = maxZoom;
            return result;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Draws a trace path polyline on the map for the given coordinates.
    /// </summary>
    public async Task DrawTracePathAsync(IReadOnlyList<(decimal Lat, decimal Lng)> path)
    {
        if (!mapInitialized || mapModule == null) return;
        try
        {
            var coords = path.Select(p => new[] { (double)p.Lat, (double)p.Lng }).ToArray();
            await mapModule.InvokeVoidAsync("drawTracePath", (object)coords);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error drawing trace path: {ex.Message}");
        }
    }

    private async Task ProcessTestMessage()
    {
        if (string.IsNullOrWhiteSpace(TestMessage))
        {
            TestResult = "Please enter a test message";
            StateHasChanged();
            return;
        }

        try
        {
            TestResult = $"Processing location for: '{TestMessage}'...";
            StateHasChanged();
            await OnTestMessage.InvokeAsync(TestMessage);
            var messageForDisplay = TestMessage;
            TestMessage = string.Empty;
            TestResult = $"Message sent for geocoding '{messageForDisplay}'";
        }
        catch (Exception ex)
        {
            TestResult = $"Error: {ex.Message}";
        }

        StateHasChanged();
    }

    public void UpdateTestResult(string result)
    {
        TestResult = result;
        StateHasChanged();
    }

    private async Task HandleTestMessageKeyPress(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs e)
    {
        if (e.Key == "Enter") await ProcessTestMessage();
    }

    private async void OnNewLocationFromService(object? sender, ViewerLocationEvent viewerEvent)
    {
        var location = viewerEvent.ForDisplay();
        if (IsTourActive)
        {
            PendingLocationQueue.Enqueue(location);
            await InvokeAsync(StateHasChanged);
            return;
        }
        await PlotLocation(location);
        await InvokeAsync(StateHasChanged);
    }

    private async void OnLocationRemovedFromService(object? sender, Guid locationId)
    {
        if (IsTourActive)
        {
            TourLocations.Remove(locationId);
            var tempQueue = new Queue<ViewerLocationEvent>();
            while (PendingLocationQueue.TryDequeue(out var queuedLocation))
            {
                if (queuedLocation.Id != locationId)
                    tempQueue.Enqueue(queuedLocation);
            }
            while (tempQueue.TryDequeue(out var q))
            {
                PendingLocationQueue.Enqueue(q);
            }
            await InvokeAsync(StateHasChanged);
            return;
        }

        await RemoveLocation(locationId);
        await InvokeAsync(StateHasChanged);
    }

    private async Task RemoveLocation(Guid locationId)
    {
        if (!mapInitialized || mapModule == null) return;

        // Remove from TourLocations for tour purposes
        TourLocations.Remove(locationId);

        // Aggregation removal
        if (locationKeyIndex.TryGetValue(locationId, out var key) &&
                   aggregatedMarkers.TryGetValue(key, out var aggregate))
        {
            var idx = aggregate.Locations.FindIndex(l => l.Id == locationId);
            ViewerLocationEvent? removedLocation = null;
            if (idx >= 0)
            {
                removedLocation = aggregate.Locations[idx];
                aggregate.Locations.RemoveAt(idx);
            }
            locationKeyIndex.Remove(locationId);

            // Also remove from user location index if this location had a UserId
            if (removedLocation != null && !string.IsNullOrEmpty(removedLocation.Value.UserId))
            {
                userLocationIndex.Remove(removedLocation.Value.UserId);
            }

            if (aggregate.Locations.Count == 0)
            {
                // Remove marker completely
                await mapModule.InvokeVoidAsync("removeMarker", aggregate.MarkerId);
                aggregatedMarkers.Remove(key);
            }
            else
            {
                // Update existing aggregated marker with new count
                var popupContent = BuildAggregatedPopupContent(aggregate);
                await mapModule.InvokeVoidAsync("updateAggregatedMarker",
                  aggregate.MarkerId,
                 aggregate.Locations.Count,
          popupContent);
            }
        }
        else
        {
            // Fallback if not found in aggregation (legacy or mismatch)
            await mapModule.InvokeVoidAsync("removeMarker", locationId.ToString());
        }

        await OnLocationRemoved.InvokeAsync(locationId);
    }

    private string BuildAggregatedPopupContent(AggregateLocation aggregate)
    {
        var count = aggregate.Locations.Count;
        // Show up to 5 distinct (service + userType) samples
        var serviceSummary = aggregate.Locations
            .GroupBy(l => l.Service)
            .Select(g => $"{g.Key}:{g.Count()}")
            .Take(3);

        var userTypeSummary = aggregate.Locations
            .GroupBy(l => l.UserType)
            .OrderByDescending(g => g.Count())
            .Select(g => $"{g.Key}:{g.Count()}")
            .Take(5);

        var firstDescription = aggregate.Locations.First().LocationDescription;
        return $"{Truncate(firstDescription, 60)}<br/>Viewers: {count}<br/>Services: {string.Join(", ", serviceSummary)}<br/>Roles: {string.Join(", ", userTypeSummary)}";
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= max ? text : text.Substring(0, max - 3) + "...";
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            ViewerLocationService.LocationPlotted -= OnNewLocationFromService;
            ViewerLocationService.LocationRemoved -= OnLocationRemovedFromService;

            navigationDebounceTimer?.Dispose();
            navigationDebounceTimer = null;

            dotNetObjectRef?.Dispose();
            dotNetObjectRef = null;

            if (mapModule != null)
            {
                try { await mapModule.InvokeVoidAsync("dispose"); } catch { }
                try { await mapModule.DisposeAsync(); } catch { }
            }

            TourLocations.Clear();
            PendingLocationQueue.Clear();
            aggregatedMarkers.Clear();
            locationKeyIndex.Clear();
            userLocationIndex.Clear();
            announcementQueue.Clear();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WARNING: Error during component disposal: {ex.Message}");
        }
    }

    /// <summary>
    /// Optional custom icon provider for marker icons.
    /// If not provided, default icon logic will be used.
    /// </summary>
    [Inject]
    public IMapIconProvider? IconProvider { get; set; }

    /// <summary>
    /// Callback method invoked from JavaScript to get the icon URL for a marker
    /// </summary>
    /// <param name="userType">User type (broadcaster, moderator, subscriber, vip, user)</param>
    /// <param name="service">Service name (Twitch, YouTube, etc.)</param>
    /// <returns>Icon URL string or null to use JavaScript fallback</returns>
    [JSInvokable]
    public Task<string?> GetIconUrl(string userType, string service)
    {
        try
        {

            Console.WriteLine($"CustomIconProvider is of type : {(IconProvider != null ? IconProvider.GetType().FullName : "null")}");

            // If a custom icon provider is configured, use it first
            if (IconProvider != null)
            {
                Console.WriteLine($"Invoking custom icon provider for userType='{userType}', service='{service}'");
                var customIconUrl = IconProvider.GetIconUrl(userType, service);
                if (!string.IsNullOrEmpty(customIconUrl))
                {
                    Console.WriteLine($"Custom icon URL provided: {customIconUrl}");
                    return Task.FromResult<string?>(customIconUrl);
                }
            }

        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error in GetIconUrl callback: {ex.Message}");
            // Return null on error to let JavaScript use fallback
        }
        Console.WriteLine($"No custom icon URL provided for userType='{userType}', service='{service}'. Using default.");
        return Task.FromResult<string?>(null);
    }

}

public enum MapZoomLevel
{
    WorldView = 1,
    ContinentalView = 2,
    CountryView = 3,
    RegionalView = 4,
    StateView = 5,
    CityView = 6,
    UrbanView = 7,
    StreetView = 8,
    BuildingView = 9,
    DetailView = 10
}