using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RIoT2.Core;
using RIoT2.Core.Models;
using RIoT2.Net.Devices.Catalog;
using RIoT2.Net.Devices.Models;
using RIoT2.Net.Devices.Services;
using RIoT2.Net.Devices.Services.DefaPower;

namespace RIoT2.Net.Devices.Tests;

/// <summary>The charging session ledger, the tariff and the monthly charging cost report.</summary>
public partial class DefaPowerTests
{
    // Night transfer from 12:30 to 13:00 (UTC is the test's local time), so the session has both prices.
    private static Dictionary<string, string> TariffParameters(string margin = "0.5") => new()
    {
        ["marginPrice"] = margin,
        ["transferTariff"] = "dayNight",
        ["transferPrice"] = "4",
        ["transferNightPrice"] = "2",
        ["transferNightStart"] = "12:30",
        ["transferNightEnd"] = "13:00",
        ["electricityTax"] = "2.8",
        ["reportHolder"] = "J. Doe, ABC-123"
    };

    private static List<ReportTemplate> LedgerReports() =>
        [new() { Id = DefaPower.Sessions, Address = DefaPower.Sessions }, new() { Id = DefaPower.MonthlyReport, Address = DefaPower.MonthlyReport }];

    private static List<CommandTemplate> LedgerCommands() =>
        [.. new[] { DefaPower.SessionUse, DefaPower.CreateReport, DefaPower.Recalculate }.Select(x => new CommandTemplate { Id = x, Address = x }),
         .. Commands(DefaPower.SessionUse)];

    private string Documents => Path.Combine(_dataDirectory, "documents");

    [TestMethod]
    public async Task ABusinessSessionBecomesAMonthlyCsvAndPdfReportWithTheTariff()
    {
        var time = new ManualTime { Now = _start };
        var api = new FakeCloudCharge();
        var device = Device(api, time, reports: [.. Reports(DefaPower.Session, DefaPower.SessionUse, DefaPower.CostQuarter), .. LedgerReports()],
            commands: LedgerCommands(), parameters: TariffParameters());
        var reports = Capture(device);
        await LogInAsync(device);
        await device.ExecuteCommandAsync(DefaPower.Prices, HourlyPrices(10).ToValue().ToJson(), CancellationToken.None);
        await ChargeAsync(device, api, time, 81);

        // Day 10 + 0.5 + 4 + 2.8 = 17.3 c/kWh, night 15.3: 5.5 kWh of each.
        var session = reports.Single(r => r.Id == $"{Connector}|session").Value;
        Assert.AreEqual(1.793, session.GetValue<double>("cost"), 1e-9);
        Assert.AreEqual((1.1, 0.055, 0.33, 0.308), (session.GetValue<double>("spotCost"), session.GetValue<double>("marginCost"),
            session.GetValue<double>("transferCost"), session.GetValue<double>("taxCost")));
        Assert.AreEqual(("private", true), (session.GetValue<string>("use"), session.GetValue<bool>("complete")), "private until marked");
        var id = session.GetValue<string>("id")!;
        Assert.AreEqual(DefaPower.SessionId(Connector, _start.AddMinutes(5)), id);
        Assert.AreEqual(0.3172, reports.First(r => r.Id == $"{Connector}|costQuarter").Value.GetValue<double>(), 1e-9,
            "the quarter costs have the tariff too");

        // Unplugged: the connector's command marks its last session.
        await device.ExecuteCommandAsync($"{Connector}|{DefaPower.SessionUse}", "\"business\"", CancellationToken.None);
        Assert.AreEqual("business", reports.Last(r => r.Id == $"{Connector}|sessionUse").Value.GetValue<string>());

        await device.ExecuteCommandAsync(DefaPower.CreateReport, "\"current\"", CancellationToken.None);
        var monthly = reports.Single(r => r.Id == DefaPower.MonthlyReport).Value;
        Assert.AreEqual(("2026-11", 1, 11d, 1.79, true), (monthly.GetValue<string>("month"), monthly.GetValue<int>("sessions"),
            monthly.GetValue<double>("energy"), monthly.GetValue<double>("cost"), monthly.GetValue<bool>("complete")));
        var csvName = monthly.GetValue<string>("csv")!;
        var pdfName = monthly.GetValue<string>("pdf")!;
        StringAssert.Matches(csvName, new Regex(@"^charging-2026-11-[0-9a-f]{8}\.csv$"));
        Assert.AreEqual(Path.ChangeExtension(csvName, ".pdf"), pdfName);

        var csv = await File.ReadAllBytesAsync(Path.Combine(Documents, csvName));
        CollectionAssert.AreEqual(Encoding.UTF8.GetPreamble(), csv[..3], "Excel reads UTF-8 with a byte order mark");
        var lines = Encoding.UTF8.GetString(csv[3..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(';')).ToList();
        Assert.AreEqual("Quarter start", lines[0][4]);
        var rows = lines.Skip(1).ToList();
        CollectionAssert.AreEqual(new[] { "2026-11-04 12:00", "2026-11-04 12:15", "2026-11-04 12:30", "2026-11-04 12:45", "2026-11-04 13:00" },
            rows.Select(r => r[4]).ToArray(), "one row per charged quarter-hour");
        CollectionAssert.AreEqual(new[] { "4,0000", "4,0000", "2,0000", "2,0000", "4,0000" }, rows.Select(r => r[8]).ToArray(), "the night transfer");
        Assert.IsTrue(rows.All(r => r[0] == id && r[1] == "Garage" && r[6] == "10,0000" && r[9] == "2,8000"));
        Assert.AreEqual(1.793, rows.Sum(r => double.Parse(r[11].Replace(',', '.'), CultureInfo.InvariantCulture)), 0.0005);

        var pdf = await File.ReadAllBytesAsync(Path.Combine(Documents, pdfName));
        var text = PdfText(pdf);
        StringAssert.Contains(text, "(EV charging cost report)");
        StringAssert.Contains(text, "(November 2026)");
        StringAssert.Contains(text, "(J. Doe, ABC-123)");
        StringAssert.Contains(text, "(1,79)", "the total");
        StringAssert.Contains(text, "(Page 1 / 1)");

        var sessions = reports.Last(r => r.Id == DefaPower.Sessions).Value;
        var listed = SessionsOf(sessions).Single();
        Assert.AreEqual((id, "business", false), ((string)listed["id"]!, (string)listed["use"]!, (bool)listed["open"]!));
        CollectionAssert.AreEquivalent(new[] { csvName, pdfName }, Entity(sessions)["documents"]!.AsArray().Select(x => (string)x!).ToList());

        // A wrong margin, fixed and recalculated: the report that was created follows.
        await device.StopAsync(CancellationToken.None);
        var fixedDevice = Device(api, time, reports: LedgerReports(), commands: LedgerCommands(), parameters: TariffParameters(margin: "1.5"));
        var after = Capture(fixedDevice);
        await fixedDevice.StartAsync(CancellationToken.None);
        await fixedDevice.ExecuteCommandAsync(DefaPower.Recalculate, "\"2026-11\"", CancellationToken.None);
        var recalculated = SessionsOf(after.Last(r => r.Id == DefaPower.Sessions).Value).Single();
        Assert.AreEqual(1.9, (double)recalculated["cost"]!, 1e-9, "1.793 + 11 kWh x 1 c");
        StringAssert.Contains(PdfText(await File.ReadAllBytesAsync(Path.Combine(Documents, pdfName))), "(1,90)");
    }

    [TestMethod]
    public async Task TheOpenSessionIsMarkedByIdAndBadInputIsRefused()
    {
        var time = new ManualTime { Now = _start };
        var api = new FakeCloudCharge();
        var device = Device(api, time, reports: [.. Reports(DefaPower.SessionUse), .. LedgerReports()], commands: LedgerCommands(),
            parameters: new() { ["defaultSessionUse"] = "business" });
        var reports = Capture(device);
        await LogInAsync(device);
        await ChargeAsync(device, api, time, 30);

        var open = SessionsOf(reports.Last(r => r.Id == DefaPower.Sessions).Value).Single();
        Assert.AreEqual(("business", true), ((string)open["use"]!, (bool)open["open"]!), "defaultSessionUse");
        var id = (string)open["id"]!;

        await device.ExecuteCommandAsync(DefaPower.SessionUse, $$"""{"id":"{{id}}","use":"private"}""", CancellationToken.None);
        Assert.AreEqual("private", reports.Last(r => r.Id == $"{Connector}|sessionUse").Value.GetValue<string>());

        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            device.ExecuteCommandAsync(DefaPower.SessionUse, """{"id":"C1-1","use":"business"}""", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() =>
            device.ExecuteCommandAsync(DefaPower.SessionUse, $$"""{"id":"{{id}}","use":"company"}""", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => device.ExecuteCommandAsync(DefaPower.SessionUse, "\"business\"", CancellationToken.None));
        foreach (var month in new[] { "\"2026-13\"", "\"../../etc\"", "\"2026-1\"", """{"month":"..\\x"}""" })
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => device.ExecuteCommandAsync(DefaPower.CreateReport, month, CancellationToken.None), month);
        Assert.IsFalse(Directory.Exists(Documents), "nothing was written");
    }

    [TestMethod]
    public async Task PricesThatComeLateCompleteTheSessionInTheLedger()
    {
        var time = new ManualTime { Now = _start };
        var api = new FakeCloudCharge();
        var device = Device(api, time, reports: [.. Reports(DefaPower.Session), .. LedgerReports()], commands: LedgerCommands());
        var reports = Capture(device);
        await LogInAsync(device);
        await ChargeAsync(device, api, time, 81);

        var session = reports.Single(r => r.Id == $"{Connector}|session").Value;
        Assert.IsNull(session.GetValue<double?>("cost"));
        Assert.IsFalse(session.GetValue<bool>("complete"));

        await device.ExecuteCommandAsync(DefaPower.Prices, HourlyPrices(10).ToValue().ToJson(), CancellationToken.None);

        var listed = SessionsOf(reports.Last(r => r.Id == DefaPower.Sessions).Value).Single();
        Assert.AreEqual((1.1, true), ((double)listed["cost"]!, (bool)listed["complete"]!));
    }

    [TestMethod]
    [DataRow("transferTariff", "weird")]
    [DataRow("transferNightStart", "25:00")]
    [DataRow("transferPrice", "-1")]
    [DataRow("defaultSessionUse", "company")]
    [DataRow("reportNumberFormat", "dot")]
    public async Task AWrongTariffStopsTheStartWithItsName(string key, string value)
    {
        var parameters = TariffParameters();
        parameters[key] = value;
        var device = Device(new FakeCloudCharge(), new ManualTime { Now = _start }, parameters: parameters);

        await Assert.ThrowsAsync<Exception>(() => device.StartAsync(CancellationToken.None));

        Assert.AreEqual(DeviceState.Error, device.State);
        StringAssert.Contains(device.StateMessage, key);
    }

    [TestMethod]
    public void TheNightTransferFollowsLocalOrStandardTime()
    {
        var helsinki = TimeZoneInfo.FindSystemTimeZoneById("Europe/Helsinki");
        var tariff = DefaPowerTariff.Create(0, "dayNight", 4, 2, "22:00", "07:00", nightInStandardTime: false, 0);
        var standard = tariff with { NightInStandardTime = true };
        var summer = new DateTimeOffset(2026, 7, 1, 19, 30, 0, TimeSpan.Zero);

        Assert.AreEqual(2, tariff.TransferAt(summer, helsinki), "22:30 summer time is night");
        Assert.AreEqual(4, standard.TransferAt(summer, helsinki), "but 21:30 standard time isn't");
        Assert.AreEqual(2, standard.TransferAt(summer.AddHours(1), helsinki));
        Assert.AreEqual(4, tariff.TransferAt(new DateTimeOffset(2026, 1, 15, 5, 0, 0, TimeSpan.Zero), helsinki), "07:00 is day");
        Assert.AreEqual(2, tariff.TransferAt(new DateTimeOffset(2026, 1, 15, 4, 45, 0, TimeSpan.Zero), helsinki));
        Assert.AreEqual(4, DefaPowerTariff.Create(0, "flat", 4, 2, "22:00", "07:00", true, 0).TransferAt(summer, helsinki));
        Assert.ThrowsExactly<ArgumentException>(() => DefaPowerTariff.Create(0, "dayNight", 4, 2, "22:00", "22:00", false, 0));
    }

    [TestMethod]
    public void ALongSessionKeepsEveryQuarterAndAGapIsEstimated()
    {
        var state = new DefaPowerConnectorState();
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        DefaPowerEnergy.AddSample(state, start, 0);
        state.Session = new DefaPowerOpenSession { Start = start, StartMeter = 0 };
        var meter = 0d;
        for (var minute = 1; minute <= 60 * 60; minute++)
        {
            if (minute is > 600 and < 660)
                continue;
            meter += minute < 600 ? 0.1 : 0.05;
            DefaPowerEnergy.AddSample(state, start.AddMinutes(minute), meter);
        }

        var quarters = state.Session.Quarters;
        Assert.HasCount(240, quarters, "60 hours of quarters, though the connector keeps 48");
        Assert.AreEqual(meter, quarters.Sum(x => x.Energy), 1e-6);
        Assert.IsLessThan(200, state.Quarters.Count);
        CollectionAssert.AreEqual(new[] { start.AddMinutes(600), start.AddMinutes(615), start.AddMinutes(630), start.AddMinutes(645) },
            quarters.Where(x => x.Estimated).Select(x => x.Start).ToArray(), "the hour without readings");
    }

    [TestMethod]
    public void TheCsvWithDecimalPointsQuotesFieldsAndThePdfBreaksPages()
    {
        var start = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        var quarters = Enumerable.Range(0, 300).Select(i => new DefaPowerSessionQuarter
        {
            Start = start.AddMinutes(15 * i),
            Energy = 1,
            Spot = -0.5,
            Margin = 0.5,
            Transfer = 4,
            Tax = 2.8,
            Estimated = i == 3
        }).ToList();
        (quarters[5].Spot, quarters[5].Margin, quarters[5].Transfer, quarters[5].Tax) = (null, null, null, null);
        var session = new DefaPowerLedgerSession
        {
            Id = "C1-1",
            ConnectorName = "Garage, left",
            Start = start,
            End = start.AddMinutes(15 * 300),
            Energy = 300,
            Use = DefaPowerUses.Business,
            PriceUnit = "c/kWh",
            Quarters = quarters
        };
        var report = new DefaPowerMonthReport
        {
            Month = "2026-11",
            Created = start.AddDays(30),
            Zone = TimeZoneInfo.Utc,
            Tariff = DefaPowerTariff.None,
            Sessions = [session],
            DecimalComma = false
        };

        var csv = Encoding.UTF8.GetString(DefaPowerReportWriter.Csv(report)[3..]).Split("\r\n");
        Assert.AreEqual("C1-1,\"Garage, left\",2026-11-02 00:00,2026-11-05 03:00,2026-11-02 00:00,1.0000,-0.5000,0.5000,4.0000,2.8000,6.8000,0.0680,", csv[1]);
        Assert.AreEqual("yes", csv[4].Split(',')[^1]);
        Assert.AreEqual(",,,,", string.Join(",", csv[6].Split(',')[7..12]), "a quarter without a price has no prices or cost");

        var pdf = DefaPowerReportWriter.Pdf(report);
        var text = PdfText(pdf);
        StringAssert.Contains(text, "(1!*)", "the session is incomplete and estimated");
        var pages = Regex.Matches(text, @"\(Page (\d+) / (\d+)\)").Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();
        Assert.IsGreaterThan(3, pages.Count);
        Assert.IsTrue(pages.All(p => p.Item2 == pages.Count.ToString(CultureInfo.InvariantCulture)));
        Assert.AreEqual(pages.Count, Regex.Matches(text, @"\(Quarter\)").Count, "every page of the session repeats the table header");
        AssertPdfStructure(pdf);
    }

    [TestMethod]
    public void PdfTextIsWinAnsiAndEscaped()
    {
        Assert.AreEqual(@"\200 \(a\) \\ \344 ?", SimplePdf.Escape("€ (a) \\ ä \u4e2d"));
        Assert.AreEqual(SimplePdf.Width("12,34", 8), SimplePdf.Width("56.78", 8), "digits and separators are the same width");
    }

    private static JsonNode Entity(ValueModel value) => JsonNode.Parse(value.GetValue<string>()!)!;

    private static List<JsonNode> SessionsOf(ValueModel value) => [.. Entity(value)["sessions"]!.AsArray().Select(x => x!)];

    private static async Task ChargeAsync(TestDefaPower device, FakeCloudCharge api, ManualTime time, int minutes)
    {
        for (var minute = 1; minute <= minutes; minute++)
        {
            time.Now = _start.AddMinutes(minute);
            api.Charge(time.Now);
            await device.PollAsync(force: false, CancellationToken.None);
        }
    }

    // The pages' content streams, inflated.
    private static string PdfText(byte[] pdf)
    {
        var latin = Encoding.Latin1.GetString(pdf);
        var text = new StringBuilder();
        foreach (Match match in Regex.Matches(latin, @"/Length (\d+) /Filter /FlateDecode >>\nstream\n"))
        {
            var length = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            using var zlib = new ZLibStream(new MemoryStream(pdf, match.Index + match.Length, length), CompressionMode.Decompress);
            using var reader = new StreamReader(zlib, Encoding.Latin1);
            text.Append(reader.ReadToEnd());
        }
        return text.ToString();
    }

    // The cross-reference table points at every object.
    private static void AssertPdfStructure(byte[] pdf)
    {
        var latin = Encoding.Latin1.GetString(pdf);
        StringAssert.StartsWith(latin, "%PDF-1.4");
        StringAssert.EndsWith(latin, "%%EOF\n");
        var startxref = int.Parse(Regex.Match(latin, @"startxref\n(\d+)\n").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.AreEqual("xref", latin.Substring(startxref, 4));
        var offsets = Regex.Matches(latin[startxref..], @"(\d{10}) 00000 n").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
        for (var i = 0; i < offsets.Count; i++)
            StringAssert.StartsWith(latin[offsets[i]..], $"{i + 1} 0 obj");
    }
}
