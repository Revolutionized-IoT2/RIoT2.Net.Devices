using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace RIoT2.Net.Devices.Services
{
    /// <summary>
    /// A minimal PDF 1.4 writer for tabular reports: A4 pages with text in Helvetica and Helvetica-Bold, lines and grey
    /// boxes. The two fonts are PDF standard fonts, so nothing is embedded; text is WinAnsi (Latin-1 and €). Coordinates
    /// are points from the bottom left corner.
    /// </summary>
    internal sealed class SimplePdf
    {
        public const double PageWidth = 595.28;
        public const double PageHeight = 841.89;

        private readonly List<StringBuilder> _pages = [];
        private int _current = -1;

        public int PageCount => _pages.Count;

        public void AddPage()
        {
            _pages.Add(new StringBuilder());
            _current = _pages.Count - 1;
        }

        /// <summary>Makes page <paramref name="index"/> (from 0) the one drawn on, for example to add footers at the end.</summary>
        public void GoToPage(int index)
        {
            if (index < 0 || index >= _pages.Count)
                throw new ArgumentOutOfRangeException(nameof(index));
            _current = index;
        }

        /// <summary>Text at (<paramref name="x"/>, <paramref name="y"/>), its baseline; right-aligned text ends at x.</summary>
        public void Text(double x, double y, string text, double size = 9, bool bold = false, bool alignRight = false)
        {
            if (alignRight)
                x -= Width(text, size, bold);
            Page.Append(CultureInfo.InvariantCulture, $"BT /{(bold ? "F2" : "F1")} {N(size)} Tf {N(x)} {N(y)} Td ({Escape(text)}) Tj ET\n");
        }

        public void Line(double x1, double y1, double x2, double y2, double width = 0.5) =>
            Page.Append(CultureInfo.InvariantCulture, $"{N(width)} w {N(x1)} {N(y1)} m {N(x2)} {N(y2)} l S\n");

        /// <summary>A filled box; <paramref name="gray"/> is 0 (black) to 1 (white).</summary>
        public void Box(double x, double y, double width, double height, double gray) =>
            Page.Append(CultureInfo.InvariantCulture, $"q {N(gray)} g {N(x)} {N(y)} {N(width)} {N(height)} re f Q\n");

        /// <summary>The width of <paramref name="text"/> in points.</summary>
        public static double Width(string text, double size, bool bold = false) =>
            text.Sum(c => CharWidth(c, bold)) * size / 1000;

        /// <summary><paramref name="text"/> cut with "..." to fit <paramref name="width"/> points.</summary>
        public static string Fit(string text, double width, double size, bool bold = false)
        {
            if (Width(text, size, bold) <= width)
                return text;
            var cut = text;
            while (cut.Length > 0 && Width(cut + "...", size, bold) > width)
                cut = cut[..^1];
            return cut + "...";
        }

        public byte[] ToBytes(string title, DateTimeOffset created)
        {
            if (_pages.Count == 0)
                AddPage();
            using var output = new MemoryStream();
            var offsets = new List<long>();
            void Write(string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                output.Write(bytes, 0, bytes.Length);
            }
            void Object(int number, string body)
            {
                offsets.Add(output.Position);
                Write($"{number} 0 obj\n{body}\nendobj\n");
            }

            // 1 catalog, 2 pages, 3-4 fonts, 5 info, then a page and its content for each page.
            output.Write([.. "%PDF-1.4\n%"u8, 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n']);
            Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
            var kids = string.Join(" ", Enumerable.Range(0, _pages.Count).Select(i => $"{6 + i * 2} 0 R"));
            Object(2, $"<< /Type /Pages /Kids [{kids}] /Count {_pages.Count} >>");
            Object(3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
            Object(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");
            Object(5, $"<< /Title ({Escape(title)}) /Producer (RIoT2) /CreationDate ({PdfDate(created)}) >>");
            for (var i = 0; i < _pages.Count; i++)
            {
                var content = Deflate(Encoding.ASCII.GetBytes(_pages[i].ToString()));
                Object(6 + i * 2, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {N(PageWidth)} {N(PageHeight)}] " +
                    $"/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {7 + i * 2} 0 R >>");
                offsets.Add(output.Position);
                Write($"{7 + i * 2} 0 obj\n<< /Length {content.Length} /Filter /FlateDecode >>\nstream\n");
                output.Write(content);
                Write("\nendstream\nendobj\n");
            }

            var xref = output.Position;
            var xrefTable = new StringBuilder();
            xrefTable.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
                xrefTable.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
            Write(xrefTable.ToString());
            Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R /Info 5 0 R >>\nstartxref\n{xref}\n%%EOF\n");
            return output.ToArray();
        }

        private StringBuilder Page => _current >= 0 ? _pages[_current] : throw new InvalidOperationException("Add a page first.");

        private static byte[] Deflate(byte[] data)
        {
            using var output = new MemoryStream();
            using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(data);
            return output.ToArray();
        }

        private static string N(double value) => Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);

        private static string PdfDate(DateTimeOffset time)
        {
            var offset = time.Offset;
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            return $"D:{time:yyyyMMddHHmmss}{sign}{Math.Abs(offset.Hours):D2}'{Math.Abs(offset.Minutes):D2}'";
        }

        /// <summary>A PDF string's content in WinAnsi: other characters become '?'; bytes above 127 are octal escapes.</summary>
        internal static string Escape(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (var c in text)
            {
                var code = WinAnsi(c);
                if (code is (byte)'(' or (byte)')' or (byte)'\\')
                    result.Append('\\').Append((char)code);
                else if (code < 32 || code > 126)
                    result.Append('\\').Append(Convert.ToString(code, 8).PadLeft(3, '0'));
                else
                    result.Append((char)code);
            }
            return result.ToString();
        }

        private static byte WinAnsi(char c) => c switch
        {
            '\t' or '\r' or '\n' => (byte)' ',
            >= ' ' and <= '~' => (byte)c,
            >= '\u00A0' and <= '\u00FF' => (byte)c,
            '€' => 0x80,
            '‘' => 0x91,
            '’' => 0x92,
            '“' => 0x93,
            '”' => 0x94,
            '•' => 0x95,
            '–' => 0x96,
            '—' => 0x97,
            _ => (byte)'?'
        };

        // The standard Helvetica and Helvetica-Bold widths of ASCII 32-126, in 1/1000 em.
        private static readonly short[] _regular =
        [
            278, 278, 355, 556, 556, 889, 667, 191, 333, 333, 389, 584, 278, 333, 278, 278,
            556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556,
            1015, 667, 667, 722, 722, 667, 611, 778, 722, 278, 500, 667, 556, 833, 722, 778,
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 278, 278, 278, 469, 556,
            333, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500, 222, 833, 556, 556,
            556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584
        ];

        private static readonly short[] _bold =
        [
            278, 333, 474, 556, 556, 889, 722, 238, 333, 333, 389, 584, 278, 333, 278, 278,
            556, 556, 556, 556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611,
            975, 722, 722, 722, 722, 667, 611, 778, 722, 278, 556, 722, 611, 833, 722, 778,
            667, 778, 722, 667, 611, 722, 667, 944, 667, 667, 611, 333, 278, 333, 584, 556,
            333, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556, 278, 889, 611, 611,
            611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584
        ];

        private static double CharWidth(char c, bool bold)
        {
            var widths = bold ? _bold : _regular;
            if (c >= ' ' && c <= '~')
                return widths[c - ' '];
            // A Latin-1 letter is about as wide as its base letter; other characters as a digit.
            var basic = c.ToString().Normalize(NormalizationForm.FormD)[0];
            return basic >= ' ' && basic <= '~' ? widths[basic - ' '] : 556;
        }
    }
}
