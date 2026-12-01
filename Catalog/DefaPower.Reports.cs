using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using RIoT2.Core;
using RIoT2.Core.Models;
using RIoT2.Core.Utils;
using RIoT2.Net.Devices.Models;
using RIoT2.Net.Devices.Services.DefaPower;
using ValueType = RIoT2.Core.ValueType;

namespace RIoT2.Net.Devices.Catalog
{
    // The charging session ledger and the monthly charging cost report.
    public partial class DefaPower
    {
        internal const string SessionUse = "sessionUse";
        internal const string CreateReport = "createReport";
        internal const string Recalculate = "recalculate";
        internal const string Sessions = "sessions";
        internal const string MonthlyReport = "monthlyReport";

        internal const string Previous = "previous";
        internal const string Current = "current";
        private const string NumberFormatComma = "comma";
        private const string NumberFormatPoint = "point";

        private static readonly Regex _month = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex _sessionStart = new(@"-(\d{1,12})$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        private DefaPowerTariff _tariff = DefaPowerTariff.None;
        private string _defaultUse = DefaPowerUses.Private;
        private string _holder = "";
        private bool _decimalComma = true;
        private bool _sessionsChanged;
        private DateTimeOffset? _sessionsQuarter;

        /// <summary>Where the report files are written: the node's documents folder; tests replace it.</summary>
        internal string DocumentsDirectory { get; set; } = NodeDocuments.Folder;

        /// <summary>The tariff the device prices new quarter-hours with.</summary>
        internal DefaPowerTariff Tariff => _tariff;

        private void ResetReports()
        {
            _tariff = DefaPowerTariff.None;
            _defaultUse = DefaPowerUses.Private;
            _holder = "";
            _decimalComma = true;
            _sessionsChanged = true;
            _sessionsQuarter = null;
        }

        // The tariff and report options; a wrong one stops the start with a message that names it.
        private void ConfigureReports()
        {
            _tariff = DefaPowerTariff.Create(Options.MarginPrice, Options.TransferTariff, Options.TransferPrice, Options.TransferNightPrice,
                Options.TransferNightStart, Options.TransferNightEnd, Options.TransferNightStandardTime, Options.ElectricityTax);
            _defaultUse = string.IsNullOrWhiteSpace(Options.DefaultSessionUse) ? DefaPowerUses.Private : Use(Options.DefaultSessionUse, "defaultSessionUse");
            _holder = (Options.ReportHolder ?? "").Trim();
            var format = (Options.ReportNumberFormat ?? "").Trim().ToLowerInvariant();
            _decimalComma = format switch
            {
                "" or NumberFormatComma => true,
                NumberFormatPoint => false,
                _ => throw new ArgumentException($"reportNumberFormat is '{NumberFormatComma}' or '{NumberFormatPoint}', not '{Options.ReportNumberFormat}'.")
            };
            _sessionsChanged = true;
        }

        private static string Use(string? text, string what)
        {
            var use = (text ?? "").Trim().ToLowerInvariant();
            return DefaPowerUses.All.Contains(use) ? use : throw new ArgumentException($"{what} is '{DefaPowerUses.Business}' or '{DefaPowerUses.Private}', not '{text}'.");
        }

        internal static string SessionId(string connectorId, DateTimeOffset start) =>
            $"{connectorId}-{start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";

        // A session from a state file written before the ledger gets its id and use; its quarters start now.
        private void UpdateOpenSession(DefaPowerConnector connector, DefaPowerOpenSession open)
        {
            if (open.Id == null || open.Use == null)
            {
                open.Id ??= SessionId(connector.Id, open.Start);
                open.Use ??= _defaultUse;
                _stateChanged = true;
                _sessionsChanged = true;
            }
            if (connector.TransactionEnergy is double charger && charger > 0 && open.ChargerEnergy != Math.Round(charger, 3))
            {
                open.ChargerEnergy = Math.Round(charger, 3);
                _stateChanged = true;
            }
            if (DefaPowerEnergy.PriceQuarters(open.Quarters, _state.Prices, _tariff, Time.LocalTimeZone))
                _stateChanged = true;
        }

        // The session goes into the ledger of the month it ended in.
        private DefaPowerLedgerSession CloseSession(DefaPowerConnector connector, DefaPowerConnectorState state, DefaPowerOpenSession open,
            DateTimeOffset end, double energy)
        {
            DefaPowerEnergy.PriceQuarters(open.Quarters, _state.Prices, _tariff, Time.LocalTimeZone);
            var closed = new DefaPowerLedgerSession
            {
                Id = open.Id ?? SessionId(connector.Id, open.Start),
                ConnectorId = connector.Id,
                ConnectorName = connector.Name,
                Start = open.Start,
                End = end,
                Energy = energy,
                ChargerEnergy = open.ChargerEnergy,
                Use = open.Use ?? _defaultUse,
                PriceUnit = _state.PriceUnit,
                Quarters = open.Quarters
            };
            var month = LocalMonth(end);
            var ledger = LoadLedger(month);
            ledger.Sessions.RemoveAll(x => x.Id == closed.Id);
            ledger.Sessions.Add(closed);
            ledger.Sessions.Sort((a, b) => a.Start.CompareTo(b.Start));
            SaveLedger(ledger);
            state.LastSessionId = closed.Id;
            state.LastSessionMonth = month;
            state.LastSessionUse = closed.Use;
            _sessionsChanged = true;
            if (closed.Use == DefaPowerUses.Business)
                RegenerateIfCreated(month);
            return closed;
        }

        // Prices that came late: the open sessions' quarters and those of the sessions that ended while prices were kept.
        private void PriceSessions(DateTimeOffset now)
        {
            foreach (var state in _state.Connectors.Values)
            {
                if (state.Session is DefaPowerOpenSession open && DefaPowerEnergy.PriceQuarters(open.Quarters, _state.Prices, _tariff, Time.LocalTimeZone))
                {
                    _stateChanged = true;
                    _sessionsChanged = true;
                }
            }
            foreach (var month in new[] { LocalMonth(now), LocalMonth(now - DefaPowerEnergy.KeepPrices) }.Distinct())
            {
                var ledger = LoadLedger(month);
                var changed = false;
                foreach (var session in ledger.Sessions)
                {
                    if (session.Quarters.Any(x => !x.Priced) && DefaPowerEnergy.PriceQuarters(session.Quarters, _state.Prices, _tariff, Time.LocalTimeZone))
                    {
                        session.PriceUnit ??= _state.PriceUnit;
                        changed = true;
                    }
                }
                if (!changed)
                    continue;
                SaveLedger(ledger);
                _sessionsChanged = true;
                RegenerateIfCreated(month);
            }
        }

        private async Task SetSessionUseAsync(string value, CancellationToken cancellationToken)
        {
            var json = CommandJson(value);
            if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String
                || !json.TryGetProperty("use", out var useValue) || useValue.ValueKind != JsonValueKind.String)
                throw new ArgumentException("The sessionUse command takes { \"id\": \"<session id>\", \"use\": \"business\" or \"private\" }.", nameof(value));
            var id = idValue.GetString()!.Trim();
            var use = Use(useValue.GetString(), "use");

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!MarkSession(id, use, months: null))
                    throw new ArgumentException($"There is no charging session {id}.", nameof(value));
                SaveStateIfChanged();
                SendSessionsReport(Time.GetUtcNow());
            }
            finally
            {
                _gate.Release();
            }
        }

        // A connector's open session, or without a car plugged in its last session.
        private async Task SetConnectorSessionUseAsync(string connectorId, string value, CancellationToken cancellationToken)
        {
            var use = Use(CommandText(value), "The session use");
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!_state.Connectors.TryGetValue(connectorId, out var state))
                    throw new DeviceNotReadyException($"DEFA Power connector {connectorId} isn't loaded yet.");
                if (state.Session is DefaPowerOpenSession open)
                    open.Id ??= SessionId(connectorId, open.Start);
                var id = state.Session?.Id ?? state.LastSessionId
                    ?? throw new InvalidOperationException("The connector has had no charging session yet.");
                var months = state.Session == null && state.LastSessionMonth != null ? new[] { state.LastSessionMonth } : null;
                if (!MarkSession(id, use, months))
                    throw new InvalidOperationException($"The charging session {id} wasn't found.");
                SaveStateIfChanged();
                SendSessionsReport(Time.GetUtcNow());
            }
            finally
            {
                _gate.Release();
            }
        }

        // Marks an open session, or a finished one in the ledger of one of the months it can have ended in.
        private bool MarkSession(string id, string use, IReadOnlyList<string>? months)
        {
            foreach (var (connectorId, state) in _state.Connectors)
            {
                if (state.Session is DefaPowerOpenSession open && open.Id == id)
                {
                    open.Use = use;
                    _stateChanged = true;
                    SendSessionUse(connectorId, use);
                    Logger.LogInformation("The open charging session {Session} is {Use}.", id, use);
                    return true;
                }
            }

            months ??= MonthsOf(id);
            foreach (var month in months)
            {
                var ledger = LoadLedger(month);
                var session = ledger.Sessions.FirstOrDefault(x => x.Id == id);
                if (session == null)
                    continue;
                var changed = session.Use != use;
                session.Use = use;
                if (changed)
                {
                    SaveLedger(ledger);
                    RegenerateIfCreated(month);
                }
                foreach (var (connectorId, state) in _state.Connectors.Where(x => x.Value.LastSessionId == id))
                {
                    state.LastSessionUse = use;
                    _stateChanged = true;
                    SendSessionUse(connectorId, use);
                }
                Logger.LogInformation("The charging session {Session} is {Use}.", id, use);
                return true;
            }
            return false;
        }

        // The id ends in the start's Unix seconds: the session ended in the month it started in or one of the next two.
        private IReadOnlyList<string> MonthsOf(string id)
        {
            var match = _sessionStart.Match(id);
            if (!match.Success || !long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                return [];
            var start = DateTimeOffset.FromUnixTimeSeconds(seconds);
            var local = TimeZoneInfo.ConvertTime(start, Time.LocalTimeZone);
            var first = new DateTime(local.Year, local.Month, 1);
            return [.. Enumerable.Range(0, 3).Select(i => first.AddMonths(i).ToString("yyyy-MM", CultureInfo.InvariantCulture))];
        }

        private async Task CreateReportAsync(string value, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var now = Time.GetUtcNow();
                var month = Month(value, now);
                var summary = WriteReport(month, now);
                Logger.LogInformation("DEFA Power wrote the charging cost report of {Month}: {Sessions} business sessions, {Files}.", month,
                    summary.Sessions, string.Join(", ", summary.Files));
                if (FindTemplate(MonthlyReport) is ReportTemplate template)
                {
                    var report = new Dictionary<string, object?>
                    {
                        ["month"] = month,
                        ["csv"] = summary.Files[0],
                        ["pdf"] = summary.Files[1],
                        ["attachments"] = summary.Files,
                        ["sessions"] = summary.Sessions,
                        ["energy"] = Math.Round(summary.Energy, 3),
                        ["cost"] = Math.Round(summary.Cost, 2),
                        ["costUnit"] = summary.CostUnit,
                        ["complete"] = summary.Complete
                    };
                    Send(template, new ValueModel(report), now, always: true);
                }
                // The sessions report lists the report files.
                SendSessionsReport(now);
            }
            finally
            {
                _gate.Release();
            }
        }

        // The month's quarter-hours get the tariff as it is now; the spot prices stay, and missing ones are filled in.
        private async Task RecalculateAsync(string value, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var now = Time.GetUtcNow();
                var month = Month(value, now);
                var ledger = LoadLedger(month);
                var zone = Time.LocalTimeZone;
                foreach (var session in ledger.Sessions)
                {
                    foreach (var quarter in session.Quarters.Where(x => x.Priced))
                        DefaPowerEnergy.Apply(quarter, _tariff, zone);
                    DefaPowerEnergy.PriceQuarters(session.Quarters, _state.Prices, _tariff, zone);
                    session.PriceUnit ??= _state.PriceUnit;
                }
                foreach (var state in _state.Connectors.Values)
                {
                    if (state.Session is DefaPowerOpenSession open && LocalMonth(now) == month)
                    {
                        foreach (var quarter in open.Quarters.Where(x => x.Priced))
                            DefaPowerEnergy.Apply(quarter, _tariff, zone);
                        _stateChanged = true;
                    }
                }
                SaveLedger(ledger);
                SaveStateIfChanged();
                Logger.LogWarning("DEFA Power recalculated the {Count} charging sessions of {Month} with the tariff: {Tariff}.", ledger.Sessions.Count,
                    month, _tariff.Describe(PriceUnit));
                RegenerateIfCreated(month);
                _sessionsChanged = true;
                SendSessionsReport(now);
            }
            finally
            {
                _gate.Release();
            }
        }

        private sealed record ReportSummary(string[] Files, int Sessions, double Energy, double Cost, string CostUnit, bool Complete);

        // The month's business sessions as CSV and PDF in the documents folder; an existing report of the month is replaced.
        private ReportSummary WriteReport(string month, DateTimeOffset now)
        {
            var ledger = LoadLedger(month);
            var sessions = ledger.Sessions.Where(x => x.Use == DefaPowerUses.Business).OrderBy(x => x.Start).ToList();
            var report = new DefaPowerMonthReport
            {
                Month = month,
                Created = TimeZoneInfo.ConvertTime(now, Time.LocalTimeZone),
                Zone = Time.LocalTimeZone,
                Tariff = _tariff,
                Sessions = sessions,
                Holder = _holder,
                PriceUnit = sessions.Select(x => x.PriceUnit).FirstOrDefault(x => x != null) ?? _state.PriceUnit,
                DecimalComma = _decimalComma
            };
            var csv = ReportFileName(month, "csv");
            var pdf = ReportFileName(month, "pdf");
            WriteDocument(csv, DefaPowerReportWriter.Csv(report));
            WriteDocument(pdf, DefaPowerReportWriter.Pdf(report));
            var costs = sessions.Select(report.CostOf).ToList();
            return new ReportSummary([csv, pdf], sessions.Count, sessions.Sum(x => x.Energy), costs.Sum(x => x.Total), report.CostUnit,
                costs.All(x => x.Complete));
        }

        // A report already created is kept up to date when its sessions change.
        private void RegenerateIfCreated(string month)
        {
            try
            {
                if (File.Exists(NodeDocuments.GetPath(DocumentsDirectory, ReportFileName(month, "csv"))))
                    WriteReport(month, Time.GetUtcNow());
            }
            catch (InvalidOperationException error)
            {
                Logger.LogWarning(error, "Could not update the charging cost report of {Month}.", month);
            }
        }

        internal string ReportFileName(string month, string extension) => $"charging-{month}-{Hash(_phoneNumber)[..8]}.{extension}";

        private void WriteDocument(string name, byte[] content)
        {
            var path = NodeDocuments.GetPath(DocumentsDirectory, name);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, content);
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Could not write the report {name}: {error.Message}", error);
            }
        }

        /// <summary>A command's month: previous, current or yyyy-MM, as text or as { "month": ... }.</summary>
        private string Month(string value, DateTimeOffset now)
        {
            var json = CommandJson(value);
            var text = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("month", out var month) && month.ValueKind == JsonValueKind.String
                ? month.GetString()
                : CommandText(value);
            text = (text ?? "").Trim();
            var local = TimeZoneInfo.ConvertTime(now, Time.LocalTimeZone);
            var thisMonth = new DateTime(local.Year, local.Month, 1);
            if (text.Length == 0 || text.Equals(Previous, StringComparison.OrdinalIgnoreCase))
                return thisMonth.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (text.Equals(Current, StringComparison.OrdinalIgnoreCase))
                return thisMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (_month.IsMatch(text))
                return DateTime.ParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            throw new ArgumentException($"The month is '{Previous}', '{Current}' or yyyy-MM, not '{text}'.", nameof(value));
        }

        private string LocalMonth(DateTimeOffset time) =>
            TimeZoneInfo.ConvertTime(time, Time.LocalTimeZone).ToString("yyyy-MM", CultureInfo.InvariantCulture);

        private string PriceUnit => string.IsNullOrWhiteSpace(_state.PriceUnit) ? "c/kWh" : _state.PriceUnit;

        internal string LedgerFile(string month) => Path.Combine(DataDirectory, $"defapower-{Hash(_phoneNumber)}-sessions-{month}.json");

        private DefaPowerLedger LoadLedger(string month)
        {
            var ledger = Read<DefaPowerLedger>(LedgerFile(month), "sessions") ?? new DefaPowerLedger();
            ledger.Month = month;
            return ledger;
        }

        private void SaveLedger(DefaPowerLedger ledger) => Write(LedgerFile(ledger.Month), ledger, "sessions");

        private void SaveStateIfChanged()
        {
            if (_stateChanged)
                SaveState();
        }

        private void SendSessionUse(string connectorId, string use)
        {
            if (FindTemplate(connectorId, SessionUse) is ReportTemplate template)
                Send(template, new ValueModel(use), Time.GetUtcNow(), always: false);
        }

        // The sessions list changes with every session and every price; an open session's energy grows each quarter-hour.
        private void SendSessionsReportIfDue(DateTimeOffset now)
        {
            var open = _state.Connectors.Values.Any(x => x.Session != null);
            if (_sessionsChanged || (open && DefaPowerEnergy.QuarterStart(now) != _sessionsQuarter))
                SendSessionsReport(now);
        }

        // This and last month's sessions, the open ones first, newest first.
        private void SendSessionsReport(DateTimeOffset now)
        {
            _sessionsChanged = false;
            _sessionsQuarter = DefaPowerEnergy.QuarterStart(now);
            if (FindTemplate(Sessions) is not ReportTemplate template)
                return;
            var local = TimeZoneInfo.ConvertTime(now, Time.LocalTimeZone);
            var thisMonth = new DateTime(local.Year, local.Month, 1);
            var months = new[] { thisMonth, thisMonth.AddMonths(-1) }.Select(x => x.ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToList();
            var connectorNames = ConnectorNames();
            var list = new List<Dictionary<string, object?>>();
            foreach (var (connectorId, state) in _state.Connectors)
            {
                if (state.Session is not DefaPowerOpenSession open)
                    continue;
                var cost = DefaPowerEnergy.CostOf(open.Quarters, _state.PriceUnit);
                list.Add(SessionItem(open.Id ?? SessionId(connectorId, open.Start), connectorId, connectorNames.GetValueOrDefault(connectorId, connectorId),
                    open.Start, null, open.Quarters.Sum(x => x.Energy), cost, _state.PriceUnit, open.Use ?? _defaultUse));
            }
            foreach (var month in months)
            {
                foreach (var session in LoadLedger(month).Sessions.OrderByDescending(x => x.Start))
                {
                    var cost = DefaPowerEnergy.CostOf(session.Quarters, session.PriceUnit, session.Energy);
                    list.Add(SessionItem(session.Id, session.ConnectorId, session.ConnectorName, session.Start, session.End, session.Energy, cost,
                        session.PriceUnit, session.Use));
                }
            }
            var value = new Dictionary<string, object?>
            {
                ["months"] = months,
                ["documents"] = months.Where(m => File.Exists(SafeDocumentPath(ReportFileName(m, "pdf"))))
                    .SelectMany(m => new[] { ReportFileName(m, "csv"), ReportFileName(m, "pdf") }).ToList(),
                ["sessions"] = list
            };
            Send(template, new ValueModel(value), now, always: false);
        }

        private string SafeDocumentPath(string name)
        {
            try
            {
                return NodeDocuments.GetPath(DocumentsDirectory, name);
            }
            catch (ArgumentException)
            {
                return "";
            }
        }

        private Dictionary<string, string> ConnectorNames()
        {
            lock (_lock)
                return _connectors.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Name);
        }

        private Dictionary<string, object?> SessionItem(string id, string connectorId, string connectorName, DateTimeOffset start, DateTimeOffset? end,
            double energy, DefaPowerCost cost, string? priceUnit, string use) => new()
            {
                ["id"] = id,
                ["connectorId"] = connectorId,
                ["connector"] = connectorName,
                ["start"] = Iso(start),
                ["end"] = end == null ? null : Iso(end),
                ["open"] = end == null,
                ["energy"] = Math.Round(energy, 3),
                ["cost"] = Math.Round(cost.Total, 2),
                ["costUnit"] = DefaPowerEnergy.CostUnit(priceUnit),
                ["use"] = use,
                ["complete"] = end != null && cost.Complete,
                ["estimated"] = cost.Estimated
            };

        private static IEnumerable<ReportTemplate> LedgerReports()
        {
            var session = ValueSchema.Entity(new Dictionary<string, ValueSchema>
            {
                ["id"] = ValueSchema.Text(),
                ["connectorId"] = ValueSchema.Text(),
                ["connector"] = ValueSchema.Text(),
                ["start"] = ValueSchema.Text(),
                ["end"] = ValueSchema.Text(),
                ["open"] = ValueSchema.Boolean(),
                ["energy"] = ValueSchema.Number("kWh", ValueSemantics.Energy),
                ["cost"] = ValueSchema.Number(),
                ["costUnit"] = ValueSchema.Text(),
                ["use"] = Choices(DefaPowerUses.All),
                ["complete"] = ValueSchema.Boolean(),
                ["estimated"] = ValueSchema.Boolean()
            });
            var sessions = ValueSchema.Entity(new Dictionary<string, ValueSchema>
            {
                ["months"] = ValueSchema.ArrayOf(ValueSchema.Text()),
                ["documents"] = ValueSchema.ArrayOf(ValueSchema.Text()),
                ["sessions"] = ValueSchema.ArrayOf(session)
            });
            sessions.Description = "This and last month's charging sessions, open ones first, and the report files in the node's documents";
            yield return new ReportTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Address = Sessions,
                Name = "DEFA Power charging sessions",
                Type = ValueType.Entity,
                Model = null,
                Schema = sessions
            };

            var monthly = ValueSchema.Entity(new Dictionary<string, ValueSchema>
            {
                ["month"] = ValueSchema.Text(),
                ["csv"] = ValueSchema.Text(),
                ["pdf"] = ValueSchema.Text(),
                ["attachments"] = ValueSchema.ArrayOf(ValueSchema.Text()),
                ["sessions"] = ValueSchema.Integer(),
                ["energy"] = ValueSchema.Number("kWh", ValueSemantics.Energy),
                ["cost"] = ValueSchema.Number(),
                ["costUnit"] = ValueSchema.Text(),
                ["complete"] = ValueSchema.Boolean()
            });
            monthly.Description = "The charging cost report the createReport command wrote: file names in the node's documents";
            yield return new ReportTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Address = MonthlyReport,
                Name = "DEFA Power monthly charging report",
                Type = ValueType.Entity,
                Model = null,
                Schema = monthly
            };
        }

        private static IEnumerable<CommandTemplate> LedgerCommands()
        {
            var use = ValueSchema.Entity(new Dictionary<string, ValueSchema>
            {
                ["id"] = ValueSchema.Text(),
                ["use"] = Choices(DefaPowerUses.All)
            });
            use.Description = "Marks a charging session business or private: its id from the sessions report";
            yield return new CommandTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Name = "DEFA Power mark charging session",
                Address = SessionUse,
                Type = ValueType.Entity,
                Model = new Dictionary<string, object?> { ["id"] = "", ["use"] = DefaPowerUses.Business },
                Schema = use
            };

            var month = ValueSchema.Text();
            month.Description = "previous, current or a month yyyy-MM";
            yield return new CommandTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Name = "DEFA Power create charging cost report",
                Address = CreateReport,
                Type = ValueType.Text,
                Model = Previous,
                Schema = month
            };

            var recalculate = ValueSchema.Text();
            recalculate.Description = "Prices a month's quarter-hours again with the tariff as it is now (previous, current or yyyy-MM)";
            yield return new CommandTemplate
            {
                Id = Guid.NewGuid().ToString(),
                Name = "DEFA Power recalculate charging costs",
                Address = Recalculate,
                Type = ValueType.Text,
                Model = Current,
                Schema = recalculate
            };
        }
    }
}
