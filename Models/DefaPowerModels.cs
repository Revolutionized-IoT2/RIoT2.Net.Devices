namespace RIoT2.Net.Devices.Models
{
    /// <summary>One connector of a DEFA Power charge point, with the state the last polls read.</summary>
    internal sealed class DefaPowerConnector
    {
        /// <summary>The connector's id; the CloudCharge API's connector endpoints take it.</summary>
        public string Id { get; set; } = "";

        /// <summary>The connector's key in the charge point's alias map; starting and stopping take it.</summary>
        public string Alias { get; set; } = "";

        public string ChargePointId { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Vendor { get; set; }
        public string? Model { get; set; }
        public string? Firmware { get; set; }
        public bool EcoModeCapable { get; set; }
        public bool ManualSchedulesCapable { get; set; }

        /// <summary>The charge current limit in amperes (maxProfileCurrent).</summary>
        public int? CurrentLimit { get; set; }

        /// <summary>The OCPP status, camelCase: available, preparing, charging, suspendedEv, ...</summary>
        public string? Status { get; set; }

        /// <summary>The charging state, camelCase: idle, evConnected, charging, suspendedEv, suspendedEvse.</summary>
        public string? ChargingState { get; set; }

        /// <summary>The lifetime energy meter in kWh.</summary>
        public double? Meter { get; set; }

        /// <summary>The energy of the current charging transaction in kWh.</summary>
        public double? TransactionEnergy { get; set; }

        /// <summary>The charging power in kW.</summary>
        public double? Power { get; set; }

        public bool? Online { get; set; }
        public string? ErrorCode { get; set; }

        public bool? EcoMode { get; set; }
        public int? EcoHoursToCharge { get; set; }
        public bool? ManualSchedules { get; set; }

        /// <summary>What pauses smart charging: none, ecoMode or manualSchedules.</summary>
        public string? PausedBy { get; set; }
        public DateTimeOffset? PausedUntil { get; set; }
        public bool? ScheduleOverridden { get; set; }

        /// <summary>The current limits the charger accepts, in amperes.</summary>
        public List<int> CurrentAlternatives { get; set; } = [];

        public bool Charging => ChargingState == DefaPowerStates.Charging;

        public DefaPowerConnector Copy()
        {
            var copy = (DefaPowerConnector)MemberwiseClone();
            copy.CurrentAlternatives = CurrentAlternatives.ToList();
            return copy;
        }
    }

    /// <summary>The CloudCharge API's states, camelCase for the reports.</summary>
    internal static class DefaPowerStates
    {
        public const string Idle = "idle";
        public const string EvConnected = "evConnected";
        public const string Charging = "charging";
        public const string SuspendedEv = "suspendedEv";
        public const string SuspendedEvse = "suspendedEvse";

        public const string PausedByNone = "none";
        public const string PausedByEcoMode = "ecoMode";
        public const string PausedByManualSchedules = "manualSchedules";

        public static readonly IReadOnlyList<string> ChargingStates = [Idle, EvConnected, Charging, SuspendedEv, SuspendedEvse];

        public static readonly IReadOnlyList<string> PausedBy = [PausedByNone, PausedByEcoMode, PausedByManualSchedules];

        public static readonly IReadOnlyList<string> Statuses =
            ["available", "preparing", "charging", "suspendedEv", "suspendedEvse", "finishing", "reserved", "unavailable", "faulted",
             "occupied", "restarting", "facilityFinishing"];

        /// <summary>
        /// An API state in camelCase: <c>SuspendedEVSE</c> is <c>suspendedEvse</c>, <c>EVConnected</c> <c>evConnected</c>,
        /// <c>UNRECOGNIZED</c> <c>unrecognized</c>.
        /// </summary>
        public static string? CamelCase(string? state)
        {
            var text = state?.Trim();
            if (string.IsNullOrEmpty(text))
                return null;
            if (text.Contains('_', StringComparison.Ordinal))
            {
                var words = text.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
                return words.Length == 0 ? null : words[0] + string.Concat(words.Skip(1).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
            }
            if (text.All(c => !char.IsLetter(c) || char.IsUpper(c)))
                return text.ToLowerInvariant();
            text = text.Replace("EVSE", "Evse", StringComparison.Ordinal).Replace("EV", "Ev", StringComparison.Ordinal);
            return char.ToLowerInvariant(text[0]) + text[1..];
        }

        /// <summary>Whether a car is plugged in: any charging state but idle, or without one, an OCPP status of a transaction.</summary>
        public static bool? Connected(string? chargingState, string? status)
        {
            if (chargingState is EvConnected or Charging or SuspendedEv or SuspendedEvse)
                return true;
            if (chargingState == Idle)
                return false;
            return status switch
            {
                "preparing" or "charging" or "suspendedEv" or "suspendedEvse" or "finishing" or "occupied" => true,
                "available" or "unavailable" or "faulted" or "reserved" => false,
                _ => null
            };
        }
    }

    /// <summary>The energy of one quarter-hour, in kWh.</summary>
    internal sealed class DefaPowerQuarter
    {
        public DateTimeOffset Start { get; set; }
        public double Energy { get; set; }
    }

    /// <summary>A charging session that is still open: a car plugged in.</summary>
    internal sealed class DefaPowerOpenSession
    {
        public DateTimeOffset Start { get; set; }
        public double StartMeter { get; set; }

        /// <summary>The session's id, <c>&lt;connector id&gt;-&lt;start in Unix seconds&gt;</c>; null in a state file written before the ledger.</summary>
        public string? Id { get; set; }

        /// <summary>business or private.</summary>
        public string? Use { get; set; }

        /// <summary>The charger's own energy of the transaction, the last one read while the car was plugged in.</summary>
        public double? ChargerEnergy { get; set; }

        /// <summary>The session's quarter-hours with their energy and, once known, their prices; never pruned.</summary>
        public List<DefaPowerSessionQuarter> Quarters { get; set; } = [];
    }

    /// <summary>
    /// A quarter-hour of a charging session: its energy in kWh and, once the spot price is known, the price components frozen
    /// at that time, in the price series' unit (c/kWh from ElectricityPrice), with VAT.
    /// </summary>
    internal sealed class DefaPowerSessionQuarter
    {
        public DateTimeOffset Start { get; set; }
        public double Energy { get; set; }

        /// <summary>Some of the energy was shared over a gap between meter readings longer than two minutes.</summary>
        public bool Estimated { get; set; }

        public double? Spot { get; set; }
        public double? Margin { get; set; }
        public double? Transfer { get; set; }
        public double? Tax { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool Priced => Spot != null;

        /// <summary>The price per kWh: spot, margin, transfer and tax.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public double? Price => Spot is double spot ? spot + (Margin ?? 0) + (Transfer ?? 0) + (Tax ?? 0) : null;
    }

    /// <summary>A finished charging session in a month's ledger, with every quarter-hour and its prices.</summary>
    internal sealed class DefaPowerLedgerSession
    {
        public string Id { get; set; } = "";
        public string ConnectorId { get; set; } = "";
        public string ConnectorName { get; set; } = "";
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }

        /// <summary>The meter's increase in kWh.</summary>
        public double Energy { get; set; }

        /// <summary>The charger's own figure for the transaction, as a cross-check.</summary>
        public double? ChargerEnergy { get; set; }

        /// <summary>business or private.</summary>
        public string Use { get; set; } = DefaPowerUses.Private;

        /// <summary>The unit of the prices: c/kWh from ElectricityPrice.</summary>
        public string? PriceUnit { get; set; }

        public List<DefaPowerSessionQuarter> Quarters { get; set; } = [];
    }

    /// <summary>A month's finished sessions, kept in <c>Data/defapower-&lt;hash&gt;-sessions-&lt;yyyy-MM&gt;.json</c>.</summary>
    internal sealed class DefaPowerLedger
    {
        /// <summary>The month, yyyy-MM, of the sessions' ends in local time.</summary>
        public string Month { get; set; } = "";
        public List<DefaPowerLedgerSession> Sessions { get; set; } = [];
    }

    /// <summary>What a charging session is for: the company report holds the business ones.</summary>
    internal static class DefaPowerUses
    {
        public const string Business = "business";
        public const string Private = "private";

        public static readonly IReadOnlyList<string> All = [Business, Private];
    }

    /// <summary>A finished charging session.</summary>
    internal sealed record DefaPowerSession(DateTimeOffset Start, DateTimeOffset End, double Energy, double? Cost);

    /// <summary>
    /// A session's cost in the cost unit, by component. <see cref="Complete"/>: every quarter with energy has a price and the
    /// quarters hold the session's energy. <see cref="Estimated"/>: some energy was shared over a gap in the readings.
    /// </summary>
    internal sealed record DefaPowerCost(double Spot, double Margin, double Transfer, double Tax, bool Complete, bool Estimated)
    {
        public double Total => Spot + Margin + Transfer + Tax;
    }

    /// <summary>One electricity price slot, in the price series' unit.</summary>
    internal sealed class DefaPowerPrice
    {
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }
        public double Price { get; set; }
    }

    /// <summary>The energy accounting of one connector, kept in the state file so a restart continues it.</summary>
    internal sealed class DefaPowerConnectorState
    {
        /// <summary>The first meter sample: quarters and hours that start before it are incomplete and not reported.</summary>
        public DateTimeOffset? Since { get; set; }
        public DateTimeOffset? SampleTime { get; set; }
        public double? SampleMeter { get; set; }

        /// <summary>The quarters of the last two days, the current one included, in time order.</summary>
        public List<DefaPowerQuarter> Quarters { get; set; } = [];
        public DateTimeOffset? LastReportedQuarter { get; set; }
        public DateTimeOffset? LastReportedHour { get; set; }
        public DateTimeOffset? LastCostedQuarter { get; set; }
        public DefaPowerOpenSession? Session { get; set; }

        /// <summary>The id and ledger month of the last finished session, which the connector's sessionUse command marks without a car plugged in.</summary>
        public string? LastSessionId { get; set; }
        public string? LastSessionMonth { get; set; }
        public string? LastSessionUse { get; set; }
    }

    /// <summary>The device's state file: the connectors' energy accounting and the electricity prices.</summary>
    internal sealed class DefaPowerState
    {
        public Dictionary<string, DefaPowerConnectorState> Connectors { get; set; } = [];
        public string? PriceUnit { get; set; }
        public List<DefaPowerPrice> Prices { get; set; } = [];
    }

    /// <summary>The CloudCharge login, kept in the token file.</summary>
    internal sealed class DefaPowerLogin
    {
        public string UserId { get; set; } = "";
        public string Token { get; set; } = "";
    }
}
