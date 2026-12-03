using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RIoT2.Core.Models;
using RIoT2.Net.Devices.Catalog;

namespace RIoT2.Net.Devices.Tests;

/// <summary>The Water Consumption device's daily statistics against a scripted meter API; nothing reaches WRM Systems.</summary>
[TestClass]
public class WaterConsumptionTests
{
    // UTC+2 without daylight saving, so the local days differ from the UTC days.
    private static readonly TimeZoneInfo _zone = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2", "Test+2");

    private string _dataDirectory = null!;

    [TestInitialize]
    public void CreateDataDirectory()
    {
        _dataDirectory = Path.Combine(AppContext.BaseDirectory, "TestData", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDirectory);
    }

    [TestCleanup]
    public void DeleteDataDirectory() => Directory.Delete(_dataDirectory, true);

    // The meter at the end of each local day: day uses 100, 200, 300, 100, 200, 300, 100 l from 3 to 9 November.
    private static readonly (string Time, double Value)[] _week =
    [
        ("2026-11-03T00:00:00", 100.0), ("2026-11-04T00:00:00", 100.1), ("2026-11-05T00:00:00", 100.3), ("2026-11-06T00:00:00", 100.6),
        ("2026-11-07T00:00:00", 100.7), ("2026-11-08T00:00:00", 100.9), ("2026-11-09T00:00:00", 101.2), ("2026-11-09T12:00:00", 101.25),
        ("2026-11-10T00:00:00", 101.3), ("2026-11-10T06:00:00", 101.35), ("2026-11-10T11:00:00", 101.4567)
    ];

    [TestMethod]
    public async Task FirstStartFetchesAYearAndReportsTodayAveragesAndTheDailyHistory()
    {
        var time = new ManualTime(Local(2026, 11, 10, 12));
        var api = new FakeMeter(_week);
        var device = Device(api, time);
        var reports = Capture(device);

        await device.StartAsync(CancellationToken.None);

        Assert.AreEqual("https://water.invalid/api?startDate=2025-11-09", api.Urls.Single(), "a year back from today");
        var values = reports.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Last().Value);
        Assert.AreEqual(101.457m, values[WaterConsumption.Meter].GetValue<decimal>());
        Assert.AreEqual(157m, values[WaterConsumption.Today].GetValue<decimal>(), "101.4567 now less 101.3 at midnight");
        Assert.AreEqual(185.7m, values[WaterConsumption.Average7Days].GetValue<decimal>(), "1300 l over 7 days, precision 1");
        Assert.AreEqual(186m, values[WaterConsumption.Average30Days].GetValue<decimal>(), "only the days with a use count");
        Assert.AreEqual(186m, values[WaterConsumption.Average365Days].GetValue<decimal>());

        var series = ForecastSeries.From(values[WaterConsumption.DailyHistory])!;
        Assert.IsNull(series.Validate());
        Assert.AreEqual((ForecastSeries.ConfirmedKind, "l", "P1D"), (series.Kind, series.Unit, series.Resolution));
        Assert.HasCount(WaterConsumption.HistoryDays, series.Points);
        var last = series.Points[^1];
        Assert.AreEqual((new DateTimeOffset(2026, 11, 8, 22, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 9, 22, 0, 0, TimeSpan.Zero), (double?)100),
            (last.Start, last.End, last.Value), "9 November, local midnight to midnight in UTC");
        CollectionAssert.AreEqual(new double?[] { null, 100, 200, 300, 100, 200, 300, 100 }, series.Points.TakeLast(8).Select(x => x.Value).ToArray(),
            "2 November has no reading the day before");

        reports.Clear();
        await device.RefreshReportAsync(device.Id, null!, CancellationToken.None);
        Assert.IsTrue(reports.IsEmpty, "nothing changed");

        await device.StopAsync(CancellationToken.None);
        var restarted = Device(api, time);
        var again = Capture(restarted);
        await restarted.StartAsync(CancellationToken.None);
        Assert.AreEqual("https://water.invalid/api?startDate=2026-11-09", api.Urls.Last(), "the kept days aren't fetched again");
        Assert.AreEqual(186m, again.Single(x => x.Id == WaterConsumption.Average30Days).Value.GetValue<decimal>());
    }

    [TestMethod]
    public async Task TodayStartsAgainAtMidnightAndYesterdayJoinsTheHistory()
    {
        var time = new ManualTime(Local(2026, 11, 10, 23, 30));
        var api = new FakeMeter([.. _week, ("2026-11-10T23:00:00", 101.5)]);
        var device = Device(api, time);
        var reports = Capture(device);
        await device.StartAsync(CancellationToken.None);
        Assert.AreEqual(200m, reports.Last(x => x.Id == WaterConsumption.Today).Value.GetValue<decimal>());

        time.Now = Local(2026, 11, 11, 0, 30);
        api.Readings = [.. api.Readings, ("2026-11-11T00:00:00", 101.52)];
        reports.Clear();
        await device.RefreshReportAsync(device.Id, null!, CancellationToken.None);

        Assert.AreEqual("https://water.invalid/api?startDate=2026-11-09", api.Urls.Last());
        Assert.AreEqual(0m, reports.Single(x => x.Id == WaterConsumption.Today).Value.GetValue<decimal>(), "the midnight reading ends yesterday");
        var series = ForecastSeries.From(reports.Single(x => x.Id == WaterConsumption.DailyHistory).Value)!;
        Assert.AreEqual((new DateTimeOffset(2026, 11, 9, 22, 0, 0, TimeSpan.Zero), (double?)220), (series.Points[^1].Start, series.Points[^1].Value));
        Assert.AreEqual(190m, reports.Single(x => x.Id == WaterConsumption.Average30Days).Value.GetValue<decimal>(), "(1300 + 220) l over 8 days");
    }

    [TestMethod]
    public async Task ADayTheMeterWentBackHasNoUse()
    {
        var time = new ManualTime(Local(2026, 11, 10, 12));
        var api = new FakeMeter([("2026-11-08T00:00:00", 500.0), ("2026-11-09T00:00:00", 500.2), ("2026-11-10T00:00:00", 0.1), ("2026-11-10T11:00:00", 0.15)]);
        var device = Device(api, time);
        var reports = Capture(device);

        await device.StartAsync(CancellationToken.None);

        var values = reports.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Last().Value);
        Assert.AreEqual(50m, values[WaterConsumption.Today].GetValue<decimal>(), "the new meter's reading");
        Assert.AreEqual(200m, values[WaterConsumption.Average7Days].GetValue<decimal>(), "9 November, when the meter was replaced, is left out");
        var series = ForecastSeries.From(values[WaterConsumption.DailyHistory])!;
        CollectionAssert.AreEqual(new double?[] { 200, null }, series.Points.TakeLast(2).Select(x => x.Value).ToArray());
    }

    [TestMethod]
    public async Task OnlyTheMeterReadingFetchesTodayAndKeepsNoFile()
    {
        var time = new ManualTime(Local(2026, 11, 10, 12));
        var api = new FakeMeter(_week);
        var device = Device(api, time, [new ReportTemplate { Id = WaterConsumption.Meter, Address = WaterConsumption.Meter }]);
        var reports = Capture(device);

        await device.StartAsync(CancellationToken.None);

        Assert.AreEqual("https://water.invalid/api?startDate=2026-11-10", api.Urls.Single());
        Assert.AreEqual(101.457m, reports.Single().Value.GetValue<decimal>());
        Assert.IsEmpty(Directory.GetFiles(_dataDirectory));
    }

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.FromHours(2)).ToUniversalTime();

    private TestWaterConsumption Device(FakeMeter api, ManualTime time, List<ReportTemplate>? reports = null)
    {
        var device = new TestWaterConsumption(api) { DataDirectory = _dataDirectory, Time = time };
        device.Initialize(new DeviceConfiguration
        {
            Id = "water-device",
            Name = "Water",
            DeviceParameters = new() { ["securityToken"] = "token", ["endpoint"] = "https://water.invalid/api" },
            ReportTemplates = reports ??
            [
                Template(WaterConsumption.Meter, "3"),
                Template(WaterConsumption.Today),
                Template(WaterConsumption.Average7Days, "1"),
                Template(WaterConsumption.Average30Days),
                Template(WaterConsumption.Average365Days),
                Template(WaterConsumption.DailyHistory)
            ],
            CommandTemplates = []
        });
        return device;
    }

    private static ReportTemplate Template(string address, string? precision = null)
    {
        var template = new ReportTemplate { Id = address, Address = address };
        if (precision != null)
            template.Parameters["precision"] = precision;
        return template;
    }

    private static ConcurrentQueue<Report> Capture(Core.Interfaces.IDevice device)
    {
        var reports = new ConcurrentQueue<Report>();
        device.ReportUpdated += (_, report) => reports.Enqueue((Report)report);
        return reports;
    }

    private sealed class FakeMeter((string Time, double Value)[] readings)
    {
        public (string Time, double Value)[] Readings { get; set; } = readings;
        public List<string> Urls { get; } = [];

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            Urls.Add(request.RequestUri!.ToString());
            var start = request.RequestUri!.Query.Split('=')[1];
            var body = new JsonObject
            {
                ["model"] = "m",
                ["serialNumber"] = "s",
                ["readings"] = new JsonArray(Readings.Where(x => string.CompareOrdinal(x.Time, start) >= 0)
                    .Select(x => (JsonNode)new JsonArray(x.Time, x.Value)).ToArray())
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString()) });
        }
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => _zone;
    }

    private sealed class TestWaterConsumption(FakeMeter api) : WaterConsumption(NullLogger.Instance)
    {
        internal override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            api.SendAsync(request);
    }
}
