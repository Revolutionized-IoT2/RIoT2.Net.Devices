using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RIoT2.Core;
using RIoT2.Core.Abstracts;
using RIoT2.Core.Interfaces;
using RIoT2.Core.Models;
using RIoT2.Core.Plugins;
using RIoT2.Core.Utils;
using ValueType = RIoT2.Core.ValueType;

namespace RIoT2.Net.Devices.Catalog
{
    /// <summary>The <see cref="WaterConsumption"/> device's parameters.</summary>
    public sealed class WaterConsumptionOptions
    {
        [DeviceParameter("securityToken", Required = true, Secret = true, Description = "Water meter API token")]
        public string SecurityToken { get; set; } = "";

        [DeviceParameter("endpoint", Default = "https://wmd.wrm-systems.fi/api/watermeter", Description = "Water meter API URL")]
        public string Endpoint { get; set; } = "";
    }

    /// <summary>
    /// A water meter through the WRM Systems API, which returns cumulative readings (m³). Reports the latest reading and,
    /// from the meter's readings at the end of each local day kept in <c>Data/</c>, the water used today, the average
    /// daily use over 7, 30 and 365 days and the use per day of the last 30 days as a series.
    /// </summary>
    [RequiresHardware("Water meter API")]
    public class WaterConsumption : AsyncDeviceBase<WaterConsumptionOptions>, IDeviceWithConfiguration
    {
        internal const string Meter = "watermeter";
        internal const string Today = "today";
        internal const string Average7Days = "average7d";
        internal const string Average30Days = "average30d";
        internal const string Average365Days = "average365d";
        internal const string DailyHistory = "dailyHistory";

        // The first start fetches this many days back; a day's use needs the reading at the end of the day before.
        internal const int BackfillDays = 366;
        internal const int HistoryDays = 30;
        private const int KeepDays = 400;

        private static readonly string[] _historyAddresses = [Today, Average7Days, Average30Days, Average365Days, DailyHistory];
        private static readonly (string Address, int Days)[] _averages = [(Average7Days, 7), (Average30Days, 30), (Average365Days, 365)];
        private static readonly JsonSerializerOptions _fileOptions = new(JsonSerializerDefaults.Web);

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly SortedDictionary<DateOnly, WaterDayEnd> _days = [];
        private readonly Dictionary<string, string> _sent = [];
        private bool _ledgerLoaded;
        private string? _securityToken = "";
        private string? _endpoint = "";

        public WaterConsumption(ILogger logger) : base(logger) { }

        internal string DataDirectory { get; set; } = "Data";

        internal TimeProvider Time { get; set; } = TimeProvider.System;

        public override void ConfigureDevice()
        {
            _securityToken = Options.SecurityToken;
            _endpoint = Options.Endpoint;
        }

        // Called by the scheduler; the refresh is defined on the device, so the report is null.
        protected override Task RefreshAsync(ReportTemplate? report, CancellationToken cancellationToken) =>
            report != null ? Task.CompletedTask : UpdateAsync(cancellationToken);

        public DeviceConfiguration GetConfigurationTemplate()
        {
            var deviceConfiguration = new DeviceConfiguration();
            deviceConfiguration.Id = Guid.NewGuid().ToString();
            deviceConfiguration.Name = "Water Consumption";
            deviceConfiguration.RefreshSchedule = "0 * * ? * *"; //every hour
            deviceConfiguration.DeviceParameters = new Dictionary<string, string>();
            deviceConfiguration.DeviceParameters.Add("securityToken", Guid.NewGuid().ToString());
            deviceConfiguration.DeviceParameters.Add("endpoint", "https://wmd.wrm-systems.fi/api/watermeter");

            deviceConfiguration.ClassFullName = this.GetType().FullName!;
            var reportConfigurations = new List<ReportTemplate>();

            reportConfigurations.Add(new ReportTemplate()
            {
                Id = Guid.NewGuid().ToString(),
                Address = Meter,
                Name = "Water consumption",
                Type = Core.ValueType.Number,
                Parameters = new Dictionary<string, string>() { { "unit", "m3" }, {"precision", "3" } }
            });
            reportConfigurations.Add(Litres(Today, "Water used today", "l"));
            reportConfigurations.Add(Litres(Average7Days, "Average daily water use, 7 days", "l/day"));
            reportConfigurations.Add(Litres(Average30Days, "Average daily water use, 30 days", "l/day"));
            reportConfigurations.Add(Litres(Average365Days, "Average daily water use, 365 days", "l/day"));
            reportConfigurations.Add(new ReportTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Address = DailyHistory,
                Name = $"Daily water use, {HistoryDays} days",
                Type = ValueType.Entity,
                Parameters = new Dictionary<string, string> { ["unit"] = "l", ["precision"] = "0" },
                Schema = ValueSchema.Forecast(new ValueSchema { Type = "number", Unit = "l", Title = "Water use" })
            });

            deviceConfiguration.CommandTemplates = null;
            deviceConfiguration.ReportTemplates = reportConfigurations;
            return deviceConfiguration;
        }

        private static ReportTemplate Litres(string address, string name, string unit) => new()
        {
            Id = Guid.NewGuid().ToString(),
            Address = address,
            Name = name,
            Type = ValueType.Number,
            Model = 0,
            Parameters = new Dictionary<string, string> { ["unit"] = unit, ["precision"] = "0" },
            Schema = ValueSchema.Number(unit, null, 0)
        };

        protected override Task StartDeviceAsync(CancellationToken cancellationToken) => UpdateAsync(cancellationToken);

        protected override async Task StopDeviceAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _sent.Clear();
                _days.Clear();
                _ledgerLoaded = false;
            }
            finally
            {
                _gate.Release();
            }
        }

        // The HTTP call; the lifecycle tests replace it.
        internal virtual Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Core.Utils.Web.SendAsync(request, cancellationToken: cancellationToken);

        private ReportTemplate? FindTemplate(string address) => ReportTemplates?.FirstOrDefault(x => x.Address == address);

        private async Task UpdateAsync(CancellationToken cancellationToken)
        {
            var history = _historyAddresses.Any(x => FindTemplate(x) != null);
            if (!history && FindTemplate(Meter) == null)
                return;

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var zone = Time.LocalTimeZone;
                var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Time.GetUtcNow(), zone).DateTime);
                if (history)
                    LoadLedger();

                // Without history only today's readings are needed; the first start with history fetches a year.
                var start = today;
                if (history)
                {
                    var earliest = today.AddDays(-BackfillDays);
                    start = _days.Count == 0 ? earliest : _days.Keys.Last().AddDays(-1);
                    if (start < earliest)
                        start = earliest;
                    if (start > today)
                        start = today;
                }

                var readings = await FetchAsync(start, zone, cancellationToken).ConfigureAwait(false);
                if (readings.Count == 0)
                    return;

                var latest = readings.MaxBy(x => x.Timestamp)!;
                SendNumber(Meter, latest.Value, 3);

                if (!history)
                    return;
                if (Merge(readings, today))
                    SaveLedger();
                SendStatistics(today, zone);
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<List<WaterConsumptionValue>> FetchAsync(DateOnly start, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            try
            {
                var url = _endpoint + $"?startDate={start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _securityToken);
                using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Water meter API returned {(int)response.StatusCode} {response.StatusCode}");

                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var values = string.IsNullOrWhiteSpace(json) ? null : Json.Deserialize<WaterConsumtionJson>(json);
                if (values?.readings == null)
                {
                    Logger.LogWarning("Water meter API response contained no readings");
                    return [];
                }

                var readings = new List<WaterConsumptionValue>();
                foreach (var reading in values.readings)
                {
                    if (reading == null || reading.Count < 2)
                        continue;
                    if (ParseTime(reading[0], zone) is not DateTime timestamp || ParseValue(reading[1]) is not decimal value)
                        continue;
                    readings.Add(new WaterConsumptionValue { Timestamp = timestamp, Value = value });
                }
                return readings;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            // The callers log these; the message becomes the device's state message.
            catch (OperationCanceledException x)
            {
                throw new TimeoutException("Could not load water consumption: the API didn't answer in time.", x);
            }
            catch (Exception x)
            {
                throw new InvalidOperationException($"Could not load water consumption: {x.Message}", x);
            }
        }

        // The meter's time stamps carry no offset: they are the meter's local time, the node's time zone.
        internal static DateTime? ParseTime(object? value, TimeZoneInfo zone)
        {
            if (value is not string text
                || !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
                return null;
            return time.Kind switch
            {
                DateTimeKind.Utc => TimeZoneInfo.ConvertTimeFromUtc(time, zone),
                DateTimeKind.Local => TimeZoneInfo.ConvertTime(time, TimeZoneInfo.Local, zone),
                _ => time
            };
        }

        private static decimal? ParseValue(object? value)
        {
            try
            {
                return value == null ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            }
            catch (Exception x) when (x is FormatException or InvalidCastException or OverflowException)
            {
                return null;
            }
        }

        // A reading at local midnight is the meter at the end of the day before.
        internal static DateOnly DayOf(DateTime timestamp) =>
            DateOnly.FromDateTime(timestamp.TimeOfDay == TimeSpan.Zero ? timestamp.AddDays(-1) : timestamp);

        // Keeps the latest reading of each day; true when the ledger changed.
        private bool Merge(List<WaterConsumptionValue> readings, DateOnly today)
        {
            var changed = false;
            foreach (var reading in readings)
            {
                var day = DayOf(reading.Timestamp);
                if (_days.TryGetValue(day, out var end) && (end.Time > reading.Timestamp || (end.Time == reading.Timestamp && end.Reading == reading.Value)))
                    continue;
                _days[day] = new WaterDayEnd { Date = day, Time = reading.Timestamp, Reading = reading.Value };
                changed = true;
            }
            foreach (var day in _days.Keys.Where(x => x < today.AddDays(-KeepDays)).ToList())
                changed |= _days.Remove(day);
            return changed;
        }

        // A day's use in litres; null without the reading of the day before, or when the meter went back (replaced).
        private decimal? UseOf(DateOnly day)
        {
            if (!_days.TryGetValue(day, out var end) || !_days.TryGetValue(day.AddDays(-1), out var before) || end.Reading < before.Reading)
                return null;
            return (end.Reading - before.Reading) * 1000m;
        }

        private void SendStatistics(DateOnly today, TimeZoneInfo zone)
        {
            // No reading yet today: nothing used since the end of yesterday.
            var usedToday = _days.ContainsKey(today) ? UseOf(today) : _days.ContainsKey(today.AddDays(-1)) ? 0m : null;
            if (usedToday is decimal used)
                SendNumber(Today, used, 0);

            foreach (var (address, length) in _averages)
            {
                var uses = Enumerable.Range(1, length).Select(x => UseOf(today.AddDays(-x))).OfType<decimal>().ToList();
                if (uses.Count > 0)
                    SendNumber(address, uses.Average(), 0);
            }

            if (FindTemplate(DailyHistory) is ReportTemplate seriesTemplate)
            {
                var precision = Precision(seriesTemplate, 0);
                var points = new List<ForecastPoint>();
                for (var day = today.AddDays(-HistoryDays); day < today; day = day.AddDays(1))
                {
                    var use = UseOf(day);
                    points.Add(new ForecastPoint(StartOf(day, zone), StartOf(day.AddDays(1), zone),
                        use is decimal litres ? (double)Math.Round(litres, precision) : null));
                }
                var key = string.Join(";", points.Select(x => $"{x.Start.UtcTicks}:{x.Value?.ToString(CultureInfo.InvariantCulture)}"));
                var series = new ForecastSeries
                {
                    IssuedAt = Time.GetUtcNow(),
                    Kind = ForecastSeries.ConfirmedKind,
                    Unit = "l",
                    Resolution = "P1D",
                    Points = points
                };
                Send(seriesTemplate, series.ToValue(), key);
            }
        }

        private static DateTimeOffset StartOf(DateOnly day, TimeZoneInfo zone)
        {
            var midnight = day.ToDateTime(TimeOnly.MinValue);
            return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).ToUniversalTime();
        }

        private void SendNumber(string address, decimal value, int defaultPrecision)
        {
            if (FindTemplate(address) is not ReportTemplate template)
                return;
            var rounded = Math.Round(value, Precision(template, defaultPrecision));
            Send(template, new ValueModel(rounded), rounded.ToString(CultureInfo.InvariantCulture));
        }

        private static int Precision(ReportTemplate template, int defaultPrecision) =>
            template.Parameters != null && template.Parameters.TryGetValue("precision", out var text)
                && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var precision)
                ? Math.Clamp(precision, 0, 6)
                : defaultPrecision;

        // Sends a report only when its value changed since the last one.
        private void Send(ReportTemplate template, ValueModel value, string key)
        {
            if (_sent.TryGetValue(template.Id, out var sent) && sent == key)
                return;
            _sent[template.Id] = key;
            SendReport(this, new Report()
            {
                Id = template.Id,
                TimeStamp = Time.GetUtcNow().ToUnixTimeSeconds(),
                Value = value,
                Filter = ""
            });
        }

        internal string LedgerFile()
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Id ?? ""));
            return Path.Combine(DataDirectory, $"water-{Convert.ToHexStringLower(hash)[..16]}.json");
        }

        private void LoadLedger()
        {
            if (_ledgerLoaded)
                return;
            _ledgerLoaded = true;
            var file = LedgerFile();
            try
            {
                var ledger = File.Exists(file) ? JsonSerializer.Deserialize<WaterLedger>(File.ReadAllText(file), _fileOptions) : null;
                foreach (var day in ledger?.Days ?? [])
                    _days[day.Date] = day;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Logger.LogWarning(error, "Could not read the water consumption file {File}; the history is fetched again.", file);
                _days.Clear();
            }
        }

        private void SaveLedger()
        {
            var file = LedgerFile();
            try
            {
                var directory = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                var temporary = file + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(new WaterLedger { Days = _days.Values.ToList() }, _fileOptions));
                File.Move(temporary, file, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Logger.LogWarning(error, "Could not save the water consumption file {File}.", file);
            }
        }
    }

    public class WaterConsumptionValue
    {
        public DateTime Timestamp { get; set; }
        public decimal Value { get; set; }
    }

    /// <summary>The meter's last reading of a local day.</summary>
    public class WaterDayEnd
    {
        public DateOnly Date { get; set; }
        public DateTime Time { get; set; }
        public decimal Reading { get; set; }
    }

    /// <summary>The days the device keeps in <c>Data/water-*.json</c> between starts.</summary>
    public class WaterLedger
    {
        public List<WaterDayEnd> Days { get; set; } = [];
    }

    public class WaterConsumtionJson
    {
        // Set by the JSON deserializer; a valid payload carries every member.
        public string model { get; set; } = null!;
        public string serialNumber { get; set; } = null!;
        public List<List<object>>? readings { get; set; }
    }
}
