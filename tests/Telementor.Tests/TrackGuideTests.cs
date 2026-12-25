using System;
using Telementor.Laps;
using Telementor.Telemetry;
using Xunit;

namespace Telementor.Tests
{
    public sealed class TrackGuideTests
    {
        private static SessionInfo Session(string track, string layout, string car) => SessionInfo.Parse(
            "WeekendInfo:\n" +
            " TrackID: 1\n" +
            $" TrackDisplayName: {track}\n" +
            $" TrackConfigName: {layout}\n" +
            "DriverInfo:\n" +
            " DriverCarIdx: 3\n" +
            " Drivers:\n" +
            " - CarIdx: 3\n" +
            "   CarPath: somecar\n" +
            $"   CarScreenName: {car}\n");

        [Theory]
        [InlineData("Circuito de Navarra", "Speed Circuit", "Porsche 911 GT3 R (992)", "iRacing Circuito de Navarra Speed Circuit Porsche 911 GT3 R (992) track guide")]
        [InlineData("Summit Point Raceway", "", "Global Mazda MX-5 Cup", "iRacing Summit Point Raceway Global Mazda MX-5 Cup track guide")]
        [InlineData("WeatherTech Raceway at Laguna Seca", "Full Course", "Ferrari 296 GT3", "iRacing WeatherTech Raceway at Laguna Seca Ferrari 296 GT3 track guide")]
        [InlineData("[Legacy] Nürburgring & Co", "24h", "A+B #1", "iRacing Nürburgring & Co 24h A+B #1 track guide")]
        public void Searches_for_the_track_layout_and_car(string track, string layout, string car, string expected)
        {
            const string start = "https://www.youtube.com/results?search_query=";
            string? url = TrackGuides.SearchUrl(Session(track, layout, car));
            Assert.NotNull(url);
            Assert.StartsWith(start, url);
            string query = url!.Substring(start.Length);
            Assert.DoesNotContain(query, c => c is '&' or '#' or '+' or ' '); // would cut the search short or change it
            Assert.Equal(expected, Uri.UnescapeDataString(query));
        }

        [Fact]
        public void Has_no_search_without_a_track_and_car()
        {
            Assert.Null(TrackGuides.SearchUrl(null));
            Assert.Null(TrackGuides.SearchUrl(Session("", "", "Ferrari 296 GT3")));
            Assert.Null(TrackGuides.SearchUrl(Session("Summit Point Raceway", "", "")));
        }
    }
}
