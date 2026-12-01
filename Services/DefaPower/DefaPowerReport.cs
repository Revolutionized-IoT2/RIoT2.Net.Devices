using System.Globalization;
using System.Text;
using RIoT2.Net.Devices.Models;

namespace RIoT2.Net.Devices.Services.DefaPower
{
    /// <summary>A month's business charging sessions, as the CSV and PDF reports show them.</summary>
    internal sealed class DefaPowerMonthReport
    {
        /// <summary>The month, yyyy-MM: the sessions that ended in it, in local time.</summary>
        public required string Month { get; init; }
        public required DateTimeOffset Created { get; init; }
        public required TimeZoneInfo Zone { get; init; }
        public required DefaPowerTariff Tariff { get; init; }

        /// <summary>The business sessions, in time order.</summary>
        public required IReadOnlyList<DefaPowerLedgerSession> Sessions { get; init; }

        /// <summary>Who the report is for: a name or a car's registration; may be empty.</summary>
        public string Holder { get; init; } = "";
        public string? PriceUnit { get; init; }

        /// <summary>Decimal comma and ';' between CSV fields (as Excel reads them in Finland); otherwise a decimal point and ','.</summary>
        public bool DecimalComma { get; init; } = true;

        public string Unit => string.IsNullOrWhiteSpace(PriceUnit) ? "c/kWh" : PriceUnit.Trim();
        public string CostUnit => DefaPowerEnergy.CostUnit(PriceUnit);

        public DefaPowerCost CostOf(DefaPowerLedgerSession session) => DefaPowerEnergy.CostOf(session.Quarters, session.PriceUnit ?? PriceUnit, session.Energy);

        public double CostOf(DefaPowerLedgerSession session, DefaPowerSessionQuarter quarter) =>
            quarter.Price is double price ? quarter.Energy * price * DefaPowerEnergy.CostFactor(session.PriceUnit ?? PriceUnit) : 0;

        /// <summary>The quarters the reports list: those with energy.</summary>
        public static IEnumerable<DefaPowerSessionQuarter> Charged(DefaPowerLedgerSession session) =>
            session.Quarters.Where(x => Math.Round(x.Energy, 4) > 0).OrderBy(x => x.Start);

        public string Local(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        public string Number(double value, int decimals)
        {
            var rounded = Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            var text = (rounded == 0 ? 0 : rounded).ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            return DecimalComma ? text.Replace('.', ',') : text;
        }
    }

    /// <summary>Writes a <see cref="DefaPowerMonthReport"/> as CSV, one row per quarter-hour, and as PDF.</summary>
    internal static class DefaPowerReportWriter
    {
        /// <summary>The CSV: one row per charged quarter-hour of each business session, in UTF-8 with a byte order mark.</summary>
        public static byte[] Csv(DefaPowerMonthReport report)
        {
            var separator = report.DecimalComma ? ';' : ',';
            var unit = report.Unit;
            var text = new StringBuilder();
            void Row(params string[] fields) => text.Append(string.Join(separator, fields.Select(f => Field(f, separator)))).Append("\r\n");

            Row("Session", "Charger", "Session start", "Session end", "Quarter start", "Energy (kWh)", $"Spot ({unit})", $"Margin ({unit})",
                $"Transfer ({unit})", $"Electricity tax ({unit})", $"Price ({unit})", $"Cost ({report.CostUnit})", "Estimated");
            foreach (var session in report.Sessions)
            {
                foreach (var quarter in DefaPowerMonthReport.Charged(session))
                {
                    Row(session.Id, session.ConnectorName, report.Local(session.Start), report.Local(session.End), report.Local(quarter.Start),
                        report.Number(quarter.Energy, 4), Optional(report, quarter.Spot), Optional(report, quarter.Margin),
                        Optional(report, quarter.Transfer), Optional(report, quarter.Tax), Optional(report, quarter.Price),
                        quarter.Priced ? report.Number(report.CostOf(session, quarter), 4) : "", quarter.Estimated ? "yes" : "");
                }
            }
            return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
        }

        private static string Optional(DefaPowerMonthReport report, double? value) => value is double number ? report.Number(number, 4) : "";

        private static string Field(string value, char separator) =>
            value.IndexOfAny([separator, '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;

        private const double Left = 40;
        private const double Right = SimplePdf.PageWidth - 40;
        private const double Top = SimplePdf.PageHeight - 50;
        private const double Bottom = 60;
        private const double RowHeight = 11;

        /// <summary>The PDF: a summary of the sessions with totals by component, then every session's quarter-hours.</summary>
        public static byte[] Pdf(DefaPowerMonthReport report)
        {
            var pdf = new SimplePdf();
            var layout = new Layout(pdf);
            var month = DateTime.ParseExact(report.Month, "yyyy-MM", CultureInfo.InvariantCulture);
            var unit = report.Unit;
            var costUnit = report.CostUnit;
            var costs = report.Sessions.Select(report.CostOf).ToList();

            pdf.Text(Left, layout.Y, "EV charging cost report", 16, bold: true);
            layout.Down(20);
            pdf.Text(Left, layout.Y, month.ToString("MMMM yyyy", CultureInfo.InvariantCulture), 12);
            layout.Down(22);
            var info = new List<(string, string)>();
            if (!string.IsNullOrWhiteSpace(report.Holder))
                info.Add(("Charged for", report.Holder.Trim()));
            var chargers = report.Sessions.Select(x => x.ConnectorName).Where(x => x.Length > 0).Distinct().ToList();
            if (chargers.Count > 0)
                info.Add(("Charger", string.Join(", ", chargers)));
            info.Add(("Period", $"{month:yyyy-MM-dd} - {month.AddMonths(1).AddDays(-1):yyyy-MM-dd}: sessions that ended in the month, local time ({report.Zone.Id})"));
            info.Add(("Price", $"spot (day-ahead market) + margin + transfer + electricity tax per quarter-hour, {unit} with VAT"));
            info.Add(("Tariff now", report.Tariff.Describe(unit, report.DecimalComma)));
            info.Add(("Created", report.Local(report.Created)));
            foreach (var (label, value) in info)
            {
                pdf.Text(Left, layout.Y, label, 9, bold: true);
                pdf.Text(Left + 75, layout.Y, SimplePdf.Fit(value, Right - Left - 75, 9), 9);
                layout.Down(13);
            }

            layout.Down(10);
            pdf.Text(Left, layout.Y, "Business charging sessions", 11, bold: true);
            layout.Down(16);
            var summary = new Table(
                [("#", Left, false), ("Start", Left + 18, false), ("End", Left + 100, false), ("kWh", 262, true), ("Spot", 312, true),
                 ("Margin", 362, true), ("Transfer", 417, true), ("Tax", 467, true), ($"Total {costUnit}", Right, true)]);
            layout.Header(summary);
            for (var i = 0; i < report.Sessions.Count; i++)
            {
                var session = report.Sessions[i];
                var cost = costs[i];
                layout.Row(summary, $"{i + 1}{(cost.Complete ? "" : "!")}{(cost.Estimated ? "*" : "")}", report.Local(session.Start),
                    report.Local(session.End), report.Number(session.Energy, 3), report.Number(cost.Spot, 2), report.Number(cost.Margin, 2),
                    report.Number(cost.Transfer, 2), report.Number(cost.Tax, 2), report.Number(cost.Total, 2));
            }
            if (report.Sessions.Count == 0)
            {
                pdf.Text(Left, layout.Y, "No business charging sessions in the month.", 8);
                layout.Down(RowHeight);
            }
            layout.Need(RowHeight + 4);
            pdf.Line(Left, layout.Y + RowHeight - 2, Right, layout.Y + RowHeight - 2);
            layout.Row(summary, bold: true, "Total", "", "", report.Number(report.Sessions.Sum(x => x.Energy), 3), report.Number(costs.Sum(x => x.Spot), 2),
                report.Number(costs.Sum(x => x.Margin), 2), report.Number(costs.Sum(x => x.Transfer), 2), report.Number(costs.Sum(x => x.Tax), 2),
                report.Number(costs.Sum(x => x.Total), 2));

            layout.Down(8);
            var notes = new List<string> { "Prices and costs include VAT. Monthly fixed fees are not included." };
            if (costs.Any(x => x.Estimated))
                notes.Add("* Estimated: the charger wasn't read for over 2 minutes, and the energy was shared evenly over the gap.");
            if (costs.Any(x => !x.Complete))
                notes.Add("! Incomplete: quarter-hours without a price, or energy from before the device kept quarter-hours; the cost is the priced part.");
            foreach (var note in notes)
            {
                layout.Need(RowHeight);
                pdf.Text(Left, layout.Y, SimplePdf.Fit(note, Right - Left, 8), 8);
                layout.Down(RowHeight);
            }

            var detail = new Table(
                [("Quarter", Left, false), ("kWh", 175, true), ($"Spot {unit}", 245, true), ("Margin", 300, true), ("Transfer", 355, true),
                 ("Tax", 405, true), ("Price", 460, true), ($"Cost {costUnit}", 530, true), ("", 538, false)]);
            for (var i = 0; i < report.Sessions.Count; i++)
            {
                var session = report.Sessions[i];
                layout.Need(RowHeight * 4 + 10);
                layout.Down(10);
                pdf.Text(Left, layout.Y, $"Session {i + 1}: {report.Local(session.Start)} - {report.Local(session.End)}, " +
                    $"{report.Number(session.Energy, 3)} kWh, {report.Number(costs[i].Total, 2)} {costUnit}" +
                    (session.ChargerEnergy is double charger ? $" (charger: {report.Number(charger, 3)} kWh)" : ""), 9, bold: true);
                layout.Down(14);
                layout.Header(detail);
                foreach (var quarter in DefaPowerMonthReport.Charged(session))
                {
                    layout.Row(detail, report.Local(quarter.Start), report.Number(quarter.Energy, 3), Price(report, quarter.Spot),
                        Price(report, quarter.Margin), Price(report, quarter.Transfer), Price(report, quarter.Tax), Price(report, quarter.Price),
                        quarter.Priced ? report.Number(report.CostOf(session, quarter), 4) : "no price", quarter.Estimated ? "*" : "");
                }
            }

            for (var page = 0; page < pdf.PageCount; page++)
            {
                pdf.GoToPage(page);
                pdf.Text(Left, 30, $"EV charging cost report {report.Month}", 7);
                pdf.Text(Right, 30, $"Page {page + 1} / {pdf.PageCount}", 7, alignRight: true);
            }
            return pdf.ToBytes($"EV charging cost report {report.Month}", report.Created);
        }

        private static string Price(DefaPowerMonthReport report, double? value) => value is double number ? report.Number(number, 3) : "";

        private sealed record Table(IReadOnlyList<(string Title, double X, bool AlignRight)> Columns);

        // A cursor down the pages: a table row that doesn't fit starts a new page, which repeats the table's header.
        private sealed class Layout
        {
            private readonly SimplePdf _pdf;

            public Layout(SimplePdf pdf)
            {
                _pdf = pdf;
                _pdf.AddPage();
                Y = Top;
            }

            public double Y { get; private set; }

            public void Down(double height) => Y -= height;

            public void Need(double height)
            {
                if (Y - height >= Bottom)
                    return;
                _pdf.AddPage();
                Y = Top;
            }

            public void Header(Table table)
            {
                Need(RowHeight * 2);
                _pdf.Box(Left - 2, Y - 3, Right - Left + 4, RowHeight, 0.9);
                Cells(table, bold: true, table.Columns.Select(c => c.Title).ToArray());
            }

            public void Row(Table table, params string[] cells) => Row(table, false, cells);

            public void Row(Table table, bool bold, params string[] cells)
            {
                if (Y - RowHeight < Bottom)
                    Header(table);
                Cells(table, bold, cells);
            }

            private void Cells(Table table, bool bold, string[] cells)
            {
                for (var i = 0; i < table.Columns.Count && i < cells.Length; i++)
                {
                    var (_, x, alignRight) = table.Columns[i];
                    _pdf.Text(x, Y, cells[i], 8, bold, alignRight);
                }
                Y -= RowHeight;
            }
        }
    }
}
