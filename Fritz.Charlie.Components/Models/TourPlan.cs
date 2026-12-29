using Fritz.Charlie.Common;

namespace Fritz.Charlie.Components.Models;

/// <summary>One place the map tour flies to, with the viewers it shows there.</summary>
public class TourStop
{
	/// <summary>The viewers shown at this stop.</summary>
	public required IReadOnlyList<ViewerLocationEvent> Locations { get; init; }

	/// <summary>The box around the viewers. The map picks the zoom that fits it.</summary>
	public required double South { get; init; }
	/// <inheritdoc cref="South"/>
	public required double West { get; init; }
	/// <inheritdoc cref="South"/>
	public required double North { get; init; }
	/// <inheritdoc cref="South"/>
	public required double East { get; init; }

	/// <summary>The middle of the box as it is drawn on the map.</summary>
	public required double CenterLatitude { get; init; }
	/// <inheritdoc cref="CenterLatitude"/>
	public required double CenterLongitude { get; init; }

	/// <summary>What the stop is called on screen. Starts as a place one of the viewers named.</summary>
	public required string Name { get; set; }

	/// <summary>Seconds in the air on the way here.</summary>
	public double FlySeconds { get; set; }

	/// <summary>Seconds to look around after landing.</summary>
	public double LookSeconds { get; set; }
}

/// <summary>A tour of the map, in the order it is flown.</summary>
/// <param name="Stops">The stops, in order.</param>
/// <param name="RollCall">Viewers too scattered for a stop, who are named at the end instead.</param>
/// <param name="DistanceKm">The length of the route between the stops.</param>
public record TourPlan(IReadOnlyList<TourStop> Stops, IReadOnlyList<ViewerLocationEvent> RollCall, double DistanceKm)
{
	/// <summary>Everyone on the tour, at a stop or in the roll call.</summary>
	public int ViewerCount => Stops.Sum(s => s.Locations.Count) + RollCall.Count;
}
