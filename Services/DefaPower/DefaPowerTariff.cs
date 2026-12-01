using System.Globalization;

namespace RIoT2.Net.Devices.Services.DefaPower
{
    /// <summary>
    /// What is added to each quarter-hour's spot price: the retailer's margin, the transfer (distribution) price, flat or
    /// with a night price, and the electricity tax. All in the price series' unit (c/kWh from ElectricityPrice), with VAT.
    /// </summary>
    internal sealed record DefaPowerTariff(double Margin, double Transfer, double? NightTransfer, TimeSpan NightStart, TimeSpan NightEnd,
        bool NightInStandardTime, double Tax)
    {
        public const string Flat = "flat";
        public const string DayNight = "dayNight";

        public static readonly DefaPowerTariff None = new(0, 0, null, TimeSpan.FromHours(22), TimeSpan.FromHours(7), false, 0);

        /// <summary>
        /// The transfer price of the quarter-hour that starts at <paramref name="start"/>: the night price when its local start
        /// time is in [NightStart, NightEnd), which may pass midnight; local time is standard (winter) time all year with
        /// <see cref="NightInStandardTime"/>, as some distribution companies use.
        /// </summary>
        public double TransferAt(DateTimeOffset start, TimeZoneInfo zone)
        {
            if (NightTransfer is not double night)
                return Transfer;
            var offset = NightInStandardTime ? zone.BaseUtcOffset : zone.GetUtcOffset(start);
            var time = start.ToOffset(offset).TimeOfDay;
            var isNight = NightStart <= NightEnd ? time >= NightStart && time < NightEnd : time >= NightStart || time < NightEnd;
            return isNight ? night : Transfer;
        }

        /// <summary>The tariff in words, for the report.</summary>
        public string Describe(string unit, bool decimalComma = false)
        {
            string Number(double value)
            {
                var text = value.ToString("0.###", CultureInfo.InvariantCulture);
                return decimalComma ? text.Replace('.', ',') : text;
            }
            var transfer = NightTransfer is double night
                ? $"day {Number(Transfer)}, night {Number(night)} {unit} ({NightStart:hh\\:mm}-{NightEnd:hh\\:mm}{(NightInStandardTime ? " standard time" : "")})"
                : $"{Number(Transfer)} {unit}";
            return $"margin {Number(Margin)} {unit}, transfer {transfer}, electricity tax {Number(Tax)} {unit}";
        }

        /// <summary>The tariff from the device's parameters; throws <see cref="ArgumentException"/> naming the parameter that is wrong.</summary>
        public static DefaPowerTariff Create(double margin, string? structure, double transfer, double nightTransfer, string? nightStart,
            string? nightEnd, bool nightInStandardTime, double tax)
        {
            Finite(margin, "marginPrice");
            NotNegative(transfer, "transferPrice");
            NotNegative(tax, "electricityTax");
            var kind = string.IsNullOrWhiteSpace(structure) ? Flat : structure.Trim();
            if (string.Equals(kind, Flat, StringComparison.OrdinalIgnoreCase))
                return new DefaPowerTariff(margin, transfer, null, None.NightStart, None.NightEnd, false, tax);
            if (!string.Equals(kind, DayNight, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"transferTariff is '{Flat}' or '{DayNight}', not '{structure}'.");

            NotNegative(nightTransfer, "transferNightPrice");
            var start = Time(nightStart, "transferNightStart", None.NightStart);
            var end = Time(nightEnd, "transferNightEnd", None.NightEnd);
            if (start == end)
                throw new ArgumentException("transferNightStart and transferNightEnd must differ.");
            return new DefaPowerTariff(margin, transfer, nightTransfer, start, end, nightInStandardTime, tax);
        }

        private static TimeSpan Time(string? text, string key, TimeSpan fallback)
        {
            if (string.IsNullOrWhiteSpace(text))
                return fallback;
            if (TimeSpan.TryParseExact(text.Trim(), [@"h\:mm", @"hh\:mm"], CultureInfo.InvariantCulture, out var time)
                && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
                return time;
            throw new ArgumentException($"{key} is a local time HH:mm, such as 22:00, not '{text}'.");
        }

        private static void Finite(double value, string key)
        {
            if (!double.IsFinite(value))
                throw new ArgumentException($"{key} must be a number.");
        }

        private static void NotNegative(double value, string key)
        {
            Finite(value, key);
            if (value < 0)
                throw new ArgumentException($"{key} can't be negative.");
        }
    }
}
