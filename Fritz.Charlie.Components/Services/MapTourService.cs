using System.Globalization;
using Fritz.Charlie.Common;
using Fritz.Charlie.Components.Models;

namespace Fritz.Charlie.Components.Services;

/// <summary>
/// Plans the map tour: which viewers share a stop, the order of the stops, and how long each one takes.
/// </summary>
public class MapTourService
{
	/// <summary>The most stops in one tour. Everyone else is named in the roll call at the end.</summary>
	public const int MaxStops = 12;

	private const double GroupWidthKm = 1200;
	private const double WidestGroupKm = 2400;
	private const double EarthRadiusKm = 6371;

	/// <summary>
	/// Plans one trip past every viewer that starts and ends near the given point.
	/// </summary>
	/// <param name="locations">The viewers on the map. Trace pins and unusable coordinates are left out.</param>
	/// <param name="startLatitude">Where the map is before the tour.</param>
	/// <param name="startLongitude">Where the map is before the tour.</param>
	public TourPlan PlanTour(IEnumerable<ViewerLocationEvent> locations, double startLatitude = 39.8283, double startLongitude = -98.5795)
	{
		var groups = Group(locations.Where(IsOnTour)).OrderByDescending(g => g.Count).ToList();
		var stops = Route(groups.Take(MaxStops).Select(CreateStop).ToList(), Project(startLatitude, startLongitude));

		var distance = 0d;
		for (var i = 0; i < stops.Count; i++)
		{
			var leg = i == 0
				? CalculateDistanceKm(startLatitude, startLongitude, stops[i].CenterLatitude, stops[i].CenterLongitude)
				: CalculateDistanceKm(stops[i - 1].CenterLatitude, stops[i - 1].CenterLongitude, stops[i].CenterLatitude, stops[i].CenterLongitude);
			if (i > 0) distance += leg;
			stops[i].FlySeconds = Math.Round(Math.Min(3.5, 1.4 + leg / 4000), 1);
			stops[i].LookSeconds = Math.Round(Math.Min(5, 2.5 + .25 * stops[i].Locations.Count), 1);
		}

		return new(stops, groups.Skip(MaxStops).SelectMany(g => g).ToList(), distance);
	}

	/// <summary>
	/// Calculates the distance in kilometers between two coordinates over the surface of the Earth.
	/// </summary>
	public double CalculateDistanceKm(double lat1, double lng1, double lat2, double lng2)
	{
		var dLat = (lat2 - lat1) * Math.PI / 180;
		var dLng = (lng2 - lng1) * Math.PI / 180;
		var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
			Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
		return EarthRadiusKm * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
	}

	/// <summary>
	/// Joins the closest groups until none can be joined without becoming too wide. A group is measured across its two
	/// farthest viewers, so a chain of neighbors cannot grow into one group that covers a continent.
	/// The width is relaxed only while there are too many stops.
	/// </summary>
	private List<List<ViewerLocationEvent>> Group(IEnumerable<ViewerLocationEvent> locations)
	{
		var groups = locations.GroupBy(l => (Math.Round(l.Latitude, 4), Math.Round(l.Longitude, 4))).Select(g => g.ToList()).ToList();
		var widths = groups.Select(a => groups.Select(b => Width(a[0], b[0])).ToList()).ToList();

		for (var limit = GroupWidthKm; ; limit += 200)
		{
			while (true)
			{
				var (closest, into, from) = (double.MaxValue, 0, 0);
				for (var i = 1; i < groups.Count; i++)
					for (var j = 0; j < i; j++)
						if (widths[i][j] < closest) (closest, into, from) = (widths[i][j], j, i);
				if (closest > limit) break;

				groups[into].AddRange(groups[from]);
				for (var k = 0; k < groups.Count; k++)
					widths[into][k] = widths[k][into] = Math.Max(widths[into][k], widths[from][k]);
				groups.RemoveAt(from);
				widths.RemoveAt(from);
				foreach (var row in widths) row.RemoveAt(from);
			}

			if (groups.Count <= MaxStops || limit >= WidestGroupKm) return groups;
		}
	}

	// The map is flat: it cannot show both sides of the date line in one frame, so they never share a stop
	private double Width(ViewerLocationEvent a, ViewerLocationEvent b) =>
		Math.Abs(a.Longitude - b.Longitude) > 180 ? double.PositiveInfinity
			: CalculateDistanceKm((double)a.Latitude, (double)a.Longitude, (double)b.Latitude, (double)b.Longitude);

	private TourStop CreateStop(List<ViewerLocationEvent> group)
	{
		double south = (double)group.Min(l => l.Latitude), north = (double)group.Max(l => l.Latitude);
		double west = (double)group.Min(l => l.Longitude), east = (double)group.Max(l => l.Longitude);
		var (latitude, longitude) = Unproject((Project(south, west).Y + Project(north, west).Y) / 2, (west + east) / 2);

		// Named after the place most of them are in, or the one nearest the middle
		var place = group.Where(l => !string.IsNullOrWhiteSpace(l.LocationDescription))
			.GroupBy(l => (l.Latitude, l.Longitude))
			.OrderByDescending(g => g.Count())
			.ThenBy(g => CalculateDistanceKm((double)g.Key.Latitude, (double)g.Key.Longitude, latitude, longitude))
			.FirstOrDefault()?.First().LocationDescription;

		return new()
		{
			Locations = group, South = south, West = west, North = north, East = east, CenterLatitude = latitude, CenterLongitude = longitude,
			Name = PlaceName(place)
		};
	}

	/// <summary>
	/// A place as it is shown on the tour. Chat is often all lower case, so that gets capitals.
	/// </summary>
	public static string PlaceName(string? description)
	{
		if (string.IsNullOrWhiteSpace(description)) return "Somewhere on Earth";
		var name = description.Trim();
		return name.Any(char.IsUpper) ? name : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
	}

	/// <summary>
	/// Orders the stops as a round trip: nearest first, then any stretch that shortens the trip when flown the other way is turned around.
	/// Distances are those on the flat map, since that is what the camera flies over.
	/// </summary>
	private static List<TourStop> Route(List<TourStop> stops, (double X, double Y) start)
	{
		var route = new List<TourStop>();
		for (var here = start; stops.Count > 0; here = Point(route[^1]))
		{
			var next = stops.MinBy(s => Length(here, Point(s)))!;
			stops.Remove(next);
			route.Add(next);
		}

		for (var improved = true; improved;)
		{
			improved = false;
			for (var i = 0; i < route.Count; i++)
				for (var j = i + 1; j < route.Count; j++)
				{
					var before = i == 0 ? start : Point(route[i - 1]);
					var after = j == route.Count - 1 ? start : Point(route[j + 1]);
					var saved = Length(before, Point(route[i])) + Length(Point(route[j]), after)
						- Length(before, Point(route[j])) - Length(Point(route[i]), after);
					if (saved < 1e-9) continue;
					route.Reverse(i, j - i + 1);
					improved = true;
				}
		}

		return route;
	}

	private static (double X, double Y) Point(TourStop stop) => Project(stop.CenterLatitude, stop.CenterLongitude);

	private static double Length((double X, double Y) a, (double X, double Y) b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

	// Web Mercator, the projection of the map tiles, in degrees
	private static (double X, double Y) Project(double latitude, double longitude) =>
		(longitude, Math.Asinh(Math.Tan(Math.Clamp(latitude, -85, 85) * Math.PI / 180)) * 180 / Math.PI);

	private static (double Latitude, double Longitude) Unproject(double y, double x) => (Math.Atan(Math.Sinh(y * Math.PI / 180)) * 180 / Math.PI, x);

	private static bool IsOnTour(ViewerLocationEvent location) =>
		location.UserType != "trace"
		&& !(Math.Abs(location.Latitude) < 1 && Math.Abs(location.Longitude) < 1)
		&& Math.Abs(location.Latitude) <= 90 && Math.Abs(location.Longitude) <= 180;
}
