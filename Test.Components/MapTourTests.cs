using Fritz.Charlie.Common;
using Fritz.Charlie.Components.Services;

namespace Test.Components;

public class MapTourTests
{
	private readonly MapTourService _tours = new();

	private static ViewerLocationEvent At(double latitude, double longitude, string place, string userType = "user") =>
		new((decimal)latitude, (decimal)longitude, place, "Twitch", userType);

	[Theory]
	[InlineData(40.7128, -74.0060, 34.0522, -118.2437, 3936)] // New York to Los Angeles
	[InlineData(51.5074, -0.1278, 48.8566, 2.3522, 344)]      // London to Paris
	[InlineData(35.6762, 139.6503, 37.7749, -122.4194, 8280)] // Tokyo to San Francisco
	[InlineData(40.7128, -74.0060, 40.7128, -74.0060, 0)]
	public void CalculateDistanceKm_ValidCoordinates_ReturnsExpectedDistance(double lat1, double lng1, double lat2, double lng2, double expectedKm)
	{
		var result = _tours.CalculateDistanceKm(lat1, lng1, lat2, lng2);

		Assert.InRange(result, expectedKm * 0.99, expectedKm * 1.01);
	}

	[Fact]
	public void PlanTour_NoLocations_ReturnsEmptyPlan()
	{
		var plan = _tours.PlanTour([]);

		Assert.Empty(plan.Stops);
		Assert.Equal(0, plan.ViewerCount);
	}

	[Fact]
	public void PlanTour_NearbyViewers_ShareAStopWithAllOfThemInItsBox()
	{
		var plan = _tours.PlanTour([At(40.71, -74.01, "New York"), At(39.95, -75.17, "Philadelphia"), At(38.91, -77.04, "Washington")]);

		var stop = Assert.Single(plan.Stops);
		Assert.Equal(3, stop.Locations.Count);
		Assert.Equal((38.91, -77.04, 40.71, -74.01), (stop.South, stop.West, stop.North, stop.East));
		Assert.InRange(stop.CenterLatitude, stop.South, stop.North);
	}

	[Fact]
	public void PlanTour_ChainOfNeighbors_DoesNotBecomeOneWideStop()
	{
		// 400 km between each, 4,400 km in all
		var chain = Enumerable.Range(0, 12).Select(i => At(40, -120 + i * 4.7, $"Town {i}"));

		var plan = _tours.PlanTour(chain);

		Assert.True(plan.Stops.Count >= 3);
		Assert.All(plan.Stops, s => Assert.True(_tours.CalculateDistanceKm(s.South, s.West, s.North, s.East) <= 1200));
	}

	[Fact]
	public void PlanTour_BothSidesOfTheDateLine_AreSeparateStopsInThePacific()
	{
		var plan = _tours.PlanTour([At(-18.14, 178.44, "Suva"), At(-17.6, 177.45, "Nadi"), At(-16.8, -179.9, "Taveuni")]);

		Assert.Equal(2, plan.Stops.Count);
		Assert.All(plan.Stops, s => Assert.True(Math.Abs(s.CenterLongitude) > 177));
	}

	[Fact]
	public void PlanTour_StopsAroundTheWorld_FliesAShortRoundTrip()
	{
		ViewerLocationEvent[] viewers =
		[
			At(51.5, -0.1, "London"), At(-33.9, 151.2, "Sydney"), At(47.6, -122.3, "Seattle"), At(28.6, 77.2, "New Delhi"),
			At(-23.6, -46.6, "Sao Paulo"), At(35.7, 139.7, "Tokyo"), At(40.7, -74.0, "New York")
		];

		var plan = _tours.PlanTour(viewers);

		var names = plan.Stops.Select(s => s.Name).ToList();
		// One loop, flown in either direction
		if (names.IndexOf("Seattle") > names.IndexOf("Tokyo")) names.Reverse();
		Assert.Equal(1, Math.Abs(names.IndexOf("Tokyo") - names.IndexOf("Sydney")));
		Assert.Equal(1, Math.Abs(names.IndexOf("New Delhi") - names.IndexOf("London")));
		Assert.InRange(plan.DistanceKm, 30_000, 52_000);
	}

	[Fact]
	public void PlanTour_MoreScatteredPlacesThanStops_NamesTheRestInTheRollCall()
	{
		// 30 lone viewers, each about 3,300 km from the next
		var scattered = Enumerable.Range(0, 30).Select(i => At(-60 + i / 10 * 45, -170 + i % 10 * 35, $"Place {i}")).ToList();

		var plan = _tours.PlanTour(scattered);

		Assert.Equal(MapTourService.MaxStops, plan.Stops.Count);
		Assert.NotEmpty(plan.RollCall);
		Assert.Equal(30, plan.ViewerCount);
	}

	[Fact]
	public void PlanTour_ManyPlaces_LeavesNobodyOut()
	{
		var random = new Random(7);
		var viewers = Enumerable.Range(0, 300).Select(i => At(random.Next(-50, 70), random.Next(-180, 180), $"Place {i}"))
			.Where(l => Math.Abs(l.Latitude) >= 1 || Math.Abs(l.Longitude) >= 1).ToList();

		var plan = _tours.PlanTour(viewers);

		Assert.Equal(viewers.Count, plan.ViewerCount);
		Assert.Equal(viewers.Select(v => v.Id).Order(), plan.Stops.SelectMany(s => s.Locations).Concat(plan.RollCall).Select(v => v.Id).Order());
	}

	[Fact]
	public void PlanTour_TracePinsAndUnusableCoordinates_AreLeftOut()
	{
		var plan = _tours.PlanTour([At(0, 0, "Nowhere"), At(95, 10, "Off the map"), At(10, 10, "Trace", "trace"), At(59.3, 18.1, "Stockholm")]);

		Assert.Equal("Stockholm", Assert.Single(plan.Stops).Name);
		Assert.Equal(1, plan.ViewerCount);
	}

	[Fact]
	public void PlanTour_LongFlightsAndBigGroups_TakeLonger()
	{
		var crowd = Enumerable.Range(0, 9).Select(i => At(51.5, i * .1, "London"));

		var plan = _tours.PlanTour([At(39, -98, "Kansas"), .. crowd]);

		var (kansas, london) = (plan.Stops.Single(s => s.Name == "Kansas"), plan.Stops.Single(s => s.Name == "London"));
		Assert.True(london.FlySeconds > kansas.FlySeconds);
		Assert.True(london.LookSeconds > kansas.LookSeconds);
		Assert.InRange(kansas.LookSeconds, 2.5, 5);
	}

	[Theory]
	[InlineData("traverse city mi", "Traverse City Mi")]
	[InlineData("Miami, FL", "Miami, FL")]
	[InlineData("  ", "Somewhere on Earth")]
	public void PlaceName_ChatText_IsReadyForTheScreen(string text, string expected) => Assert.Equal(expected, MapTourService.PlaceName(text));
}
