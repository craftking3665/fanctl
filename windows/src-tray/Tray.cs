// "Lüfter": icon next to the clock showing the CPU temperature, with a popup for profiles,
// boost, automation rules, temperatures and fans. Windows counterpart of the KDE panel
// widget of craftking3665/fanctl (MIT), same content, same polling (5 s, 1.5 s while open).
//
// Runs without admin rights and only talks to the service through its pipe.
// Left click: popup · middle click: 30 s boost · right click: menu.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Lüfter")]
[assembly: System.Reflection.AssemblyProduct("fanctl für Windows")]
[assembly: System.Reflection.AssemblyVersion("0.1.0.0")]

namespace Fanctl
{
    // ───────────────────────────── State from the service ─────────────────────────────

    /// Just enough JSON for the service's answers.
    static class Json
    {
        public static Dictionary<string, object> Parse(string s)
        {
            int i = 0;
            Dictionary<string, object> d = Val(s, ref i) as Dictionary<string, object>;
            if (d == null) throw new FormatException();
            return d;
        }
        static void Ws(string s, ref int i) { while (char.IsWhiteSpace(s[i])) i++; }
        static object Val(string s, ref int i)
        {
            Ws(s, ref i);
            char c = s[i];
            if (c == '"') return Str(s, ref i);
            if (c == '{')
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                for (i++, Ws(s, ref i); s[i] != '}'; Ws(s, ref i))
                {
                    if (s[i] == ',') { i++; Ws(s, ref i); }
                    string k = Str(s, ref i);
                    Ws(s, ref i);
                    if (s[i++] != ':') throw new FormatException();
                    d[k] = Val(s, ref i);
                }
                i++;
                return d;
            }
            if (c == '[')
            {
                List<object> l = new List<object>();
                for (i++, Ws(s, ref i); s[i] != ']'; Ws(s, ref i))
                {
                    if (s[i] == ',') i++;
                    l.Add(Val(s, ref i));
                }
                i++;
                return l;
            }
            int st = i;
            while (i < s.Length && ",]} \r\n".IndexOf(s[i]) < 0) i++;
            string t = s.Substring(st, i - st);
            return t == "null" ? null : t == "true" ? true : t == "false" ? false : (object)double.Parse(t, CultureInfo.InvariantCulture);
        }
        static string Str(string s, ref int i)
        {
            if (s[i++] != '"') throw new FormatException();
            StringBuilder o = new StringBuilder();
            for (; s[i] != '"'; i++)
            {
                if (s[i] != '\\') { o.Append(s[i]); continue; }
                i++;
                if (s[i] == 'u') { o.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; }
                else o.Append(s[i]);
            }
            i++;
            return o.ToString();
        }
    }

    sealed class Prof { public string Id, Label, Desc, Icon; }
    sealed class Sens { public string Name; public double? Temp; public double Crit; }
    sealed class FanInfo { public string Name, Unit; public double Pct; public double? Feedback; public bool Released; }
    sealed class RuleInfo { public bool Time; public string Pattern, From, To, Days, Profile; }

    sealed class Snapshot
    {
        public string Profile, Mode, Reason, ManualProfile;
        public int BoostLeft, AutoRule;
        public bool Dry, Automation;
        public List<Prof> Profiles = new List<Prof>();
        public List<Sens> Sensors = new List<Sens>();
        public List<FanInfo> Fans = new List<FanInfo>();
        public List<RuleInfo> Rules = new List<RuleInfo>();

        static IEnumerable<Dictionary<string, object>> Items(object l) { foreach (object o in (List<object>)l) yield return (Dictionary<string, object>)o; }

        public Snapshot(string json)
        {
            Dictionary<string, object> d = Json.Parse(json);
            Profile = (string)d["profile"]; Mode = (string)d["mode"]; Reason = (string)d["auto_reason"]; ManualProfile = (string)d["manual_profile"];
            BoostLeft = (int)(double)d["boost_left"]; AutoRule = (int)(double)d["auto_rule"];
            Dry = (bool)d["dry"]; Automation = (bool)d["automation"];
            foreach (Dictionary<string, object> x in Items(d["profiles"])) Profiles.Add(new Prof { Id = (string)x["id"], Label = (string)x["label"], Desc = (string)x["desc"], Icon = (string)x["icon"] });
            foreach (Dictionary<string, object> x in Items(d["sensors"])) Sensors.Add(new Sens { Name = (string)x["name"], Temp = (double?)x["temp"], Crit = (double)x["crit"] });
            foreach (Dictionary<string, object> x in Items(d["fans"])) Fans.Add(new FanInfo { Name = (string)x["name"], Pct = (double)x["pct"], Feedback = (double?)x["feedback"], Unit = (string)x["unit"], Released = (bool)x["released"] });
            foreach (Dictionary<string, object> x in Items(d["rules"])) Rules.Add(new RuleInfo { Time = (string)x["kind"] == "time", Pattern = (string)x["pattern"], From = (string)x["from"], To = (string)x["to"], Days = (string)x["days"], Profile = (string)x["profile"] });
        }

        public string Label(string id) { Prof p = Profiles.Find(delegate(Prof x) { return x.Id == id; }); return p == null ? id : p.Label; }
        public Sens Sensor(string n) { return Sensors.Find(delegate(Sens s) { return s.Name == n; }); }
        public bool Hot { get { return Mode == "critical"; } }
        public bool Loud { get { return Mode == "boost" || Profile == "max"; } }

        public string ModeText()
        {
            switch (Mode)
            {
                case "critical": return "KRITISCH – alle Lüfter 100 %";
                case "boost": return BoostLeft < 0 ? "Boost aktiv" : "Boost · noch " + BoostLeft + " s";
                case "manual": return "Von Hand";
                default: return Dry ? "Probelauf" : "";
            }
        }
        public string AutoText()
        {
            if (!Automation) return "Aus – das gewählte Profil bleibt aktiv";
            if (AutoRule >= 0) return "Regel " + (AutoRule + 1) + ": " + Reason + " → " + Label(Profile);
            return "Keine Regel passt → " + Label(ManualProfile);
        }
        public static string Deg(Sens s) { return s == null || !s.Temp.HasValue ? "–" : Math.Round(s.Temp.Value) + " °C"; }
        public static string RuleText(RuleInfo r)
        {
            if (!r.Time) return r.Pattern == "@steam" ? "Ein Steam-Spiel läuft" : r.Pattern + " läuft";
            string d = r.Days == "" ? "täglich" : r.Days == "mon-fri" ? "Mo–Fr" : r.Days == "sat-sun" ? "Sa–So"
                : r.Days.Replace("mon", "Mo").Replace("tue", "Di").Replace("wed", "Mi").Replace("thu", "Do").Replace("fri", "Fr").Replace("sat", "Sa").Replace("sun", "So").Replace(",", ", ");
            return r.From + "–" + r.To + " · " + d;
        }
    }

    // ───────────────────────────── Look ─────────────────────────────

    sealed class Look
    {
        public Color Back, Text, Dim, Hover, Sel, Button, Border, Accent, Track, Red, Green, Yellow;
        static Color C(int rgb) { return Color.FromArgb(255, Color.FromArgb(rgb)); }

        public static readonly Look DarkLook = new Look { Back = C(0x2B2B2B), Text = C(0xFFFFFF), Dim = C(0xB0B0B0), Hover = C(0x383838), Sel = C(0x4D4D4D), Button = C(0x3B3B3B), Border = C(0x505050), Accent = C(0x4C8DFF), Track = C(0x1C1C1C), Red = C(0xFF7B72), Green = C(0x3FC380), Yellow = C(0xF5B83D) };
        public static readonly Look LightLook = new Look { Back = C(0xF6F6F6), Text = C(0x1B1B1B), Dim = C(0x5C5C5C), Hover = C(0xEAEAEA), Sel = C(0xDADADA), Button = C(0xFFFFFF), Border = C(0xCFCFCF), Accent = C(0x2F6FE4), Track = C(0xDADADA), Red = C(0xC42B1C), Green = C(0x0F7B3E), Yellow = C(0x9D5D00) };

        /// The theme of the taskbar decides, as for Windows' own popups.
        public static Look Current()
        {
            object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
            return v is int && (int)v != 0 ? LightLook : DarkLook;
        }

        /// The fan from the original icon (24 x 24)
        public static GraphicsPath FanPath()
        {
            GraphicsPath p = new GraphicsPath(FillMode.Winding);
            for (int i = 0; i < 3; i++)
                using (GraphicsPath b = new GraphicsPath())
                using (Matrix m = new Matrix())
                {
                    b.AddBeziers(new[] { new PointF(12, 9.6f), new PointF(11.6f, 7), new PointF(12.2f, 4.2f), new PointF(14, 2.7f), new PointF(15.6f, 1.4f), new PointF(18.1f, 2), new PointF(18.4f, 3.9f),
                        new PointF(18.7f, 5.9f), new PointF(16.6f, 7.5f), new PointF(14.8f, 8.5f), new PointF(13.8f, 9.1f), new PointF(12.9f, 9.5f), new PointF(12, 9.6f) });
                    b.CloseFigure();
                    m.RotateAt(120 * i, new PointF(12, 12));
                    b.Transform(m);
                    p.AddPath(b, false);
                }
            p.AddEllipse(9.8f, 9.8f, 4.4f, 4.4f);
            return p;
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        /// Tray icon: the CPU temperature as large as possible, or the fan if there is none.
        public static Icon TrayIcon(string text, Color c, Size z)
        {
            using (Bitmap b = new Bitmap(z.Width, z.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b))
                using (SolidBrush br = new SolidBrush(c))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    if (text == null)
                        using (GraphicsPath p = FanPath())
                        {
                            g.ScaleTransform(z.Width / 24f, z.Height / 24f);
                            g.FillPath(br, p);
                            using (Pen pen = new Pen(c, 1.6f)) g.DrawEllipse(pen, 1.6f, 1.6f, 20.8f, 20.8f);
                        }
                    else
                        using (FontFamily ff = new FontFamily("Segoe UI"))
                        using (GraphicsPath p = new GraphicsPath(), full = new GraphicsPath())
                        {
                            p.AddString(text, ff, (int)FontStyle.Bold, 100, PointF.Empty, StringFormat.GenericTypographic);
                            full.AddString(text.Length > 2 ? "188" : "88", ff, (int)FontStyle.Bold, 100, PointF.Empty, StringFormat.GenericTypographic);
                            RectangleF r = p.GetBounds(), f = full.GetBounds();
                            float s = Math.Min(z.Width / f.Width, z.Height / f.Height); // same size whatever the digits
                            g.TranslateTransform(z.Width / 2f, z.Height / 2f);
                            g.ScaleTransform(s, s);
                            g.TranslateTransform(-(r.X + r.Width / 2), -(r.Y + r.Height / 2));
                            g.FillPath(br, p);
                        }
                }
                IntPtr h = b.GetHicon();
                try { using (Icon i = Icon.FromHandle(h)) return (Icon)i.Clone(); }
                finally { DestroyIcon(h); }
            }
        }
    }

    // ───────────────────────────── Popup ─────────────────────────────

    sealed class Popup : Form
    {
        sealed class Hit { public string Key, Tip; public Rectangle R; public Action Do; }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        [DllImport("user32.dll")] static extern int GetDpiForWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        public Snapshot S;
        public string Err = "", CmdErr = "", Busy = "";
        public bool RulesOpen, Adding;
        public int Kind;
        public Look L = Look.DarkLook;
        public double HiddenAt = -10;
        readonly Action<string> send;
        readonly Action startService;

        int days, prof;
        readonly TextBox from = Box("22:00"), to = Box("07:00"), prog = Box("");
        readonly ToolTip tip = new ToolTip();
        List<Hit> hits = new List<Hit>();
        string hover = "", pressed = "";
        int scroll, content;
        float dpi;
        Font text, bold, small, head, glyph, glyphSmall;

        static TextBox Box(string s) { return new TextBox { BorderStyle = BorderStyle.None, Text = s, Visible = false, MaxLength = 64 }; }

        public Popup(Action<string> sendCmd, Action start)
        {
            send = sendCmd;
            startService = start;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            TopMost = true;
            KeyPreview = true;
            Text = "Lüfter";
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            foreach (TextBox b in new[] { from, to, prog })
            {
                Controls.Add(b);
                b.TextChanged += delegate { Invalidate(); };
            }
        }

        protected override CreateParams CreateParams { get { CreateParams p = base.CreateParams; p.ExStyle |= 0x80; return p; } } // not in Alt+Tab

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2; // DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND
            DwmSetWindowAttribute(Handle, 33, ref round, 4);
        }

        public void Open()
        {
            L = Look.Current();
            scroll = 0;
            CmdErr = "";
            Rectangle w = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(w.Right - Width, w.Bottom - Height); // on that screen, so its scaling applies
            Relayout();
            Show();
            Relayout();
            SetForegroundWindow(Handle);
            Activate();
        }

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); HiddenAt = Clock.Now; Hide(); }
        protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } base.OnFormClosing(e); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { if (Adding) { Adding = false; Relayout(); } else Hide(); e.SuppressKeyPress = true; }
            if (e.KeyCode == Keys.Enter && Adding && Valid()) { AddRule(); e.SuppressKeyPress = true; }
            base.OnKeyDown(e);
        }

        int Px(double v) { return (int)Math.Round(v * dpi / 96); }

        void Fonts()
        {
            float d = GetDpiForWindow(Handle);
            if (d == dpi) return;
            dpi = d;
            text = F("Segoe UI", 14, FontStyle.Regular); bold = F("Segoe UI", 14, FontStyle.Bold); small = F("Segoe UI", 12, FontStyle.Regular);
            head = F("Segoe UI Semibold", 17, FontStyle.Regular); glyph = F("Segoe Fluent Icons", 22, FontStyle.Regular); glyphSmall = F("Segoe Fluent Icons", 14, FontStyle.Regular);
            from.Font = to.Font = prog.Font = text;
        }
        Font F(string name, double px, FontStyle st) { return new Font(name, (float)(px * dpi / 96), st, GraphicsUnit.Pixel); }

        /// Measure, resize (anchored above the clock), repaint.
        public void Relayout()
        {
            Fonts();
            foreach (TextBox b in new[] { from, to, prog }) { b.BackColor = L.Track; b.ForeColor = L.Text; }
            Rectangle w = Screen.FromPoint(new Point(Right - 1, Bottom - 1)).WorkingArea;
            int width = Px(440), gap = Px(12);
            using (Graphics g = CreateGraphics()) content = Render(g, width, false);
            int h = Math.Min(content, w.Height - 2 * gap);
            scroll = Math.Max(0, Math.Min(scroll, content - h));
            Rectangle r = new Rectangle(w.Right - width - gap, w.Bottom - h - gap, width, h);
            if (Bounds != r) Bounds = r;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            scroll = Math.Max(0, Math.Min(scroll - e.Delta / 2, content - Height));
            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnPaint(PaintEventArgs e) { e.Graphics.Clear(L.Back); Render(e.Graphics, Width, true); }

        // ── Mouse ──

        Hit At(Point p) { return hits.FindLast(delegate(Hit h) { return h.R.Contains(p); }); }
        void SetHover(Hit h)
        {
            string k = h == null ? "" : h.Key;
            if (k == hover) return;
            hover = k;
            Cursor = h == null ? Cursors.Default : Cursors.Hand;
            tip.SetToolTip(this, h == null ? null : h.Tip);
            Invalidate();
        }
        protected override void OnMouseMove(MouseEventArgs e) { SetHover(At(e.Location)); base.OnMouseMove(e); }
        protected override void OnMouseLeave(EventArgs e) { SetHover(null); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { Hit h = At(e.Location); pressed = h == null || e.Button != MouseButtons.Left ? "" : h.Key; base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            // Same element at press and release, so a refresh in between cannot redirect a click.
            Hit h = At(e.Location);
            if (h != null && h.Key == pressed) h.Do();
            pressed = "";
            base.OnMouseUp(e);
        }

        // ── Drawing ── One pass from top to bottom; with draw = false it only measures.

        void Str(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags fl)
        {
            TextRenderer.DrawText(g, s, f, r, c, fl | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }
        const TextFormatFlags Left1 = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        const TextFormatFlags Right1 = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        const TextFormatFlags Center1 = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        const TextFormatFlags Wrap = TextFormatFlags.Left | TextFormatFlags.WordBreak;

        int Tall(Graphics g, string s, Font f, int width) { return TextRenderer.MeasureText(g, s, f, new Size(width, 10000), Wrap | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Height; }
        int Wide(Graphics g, string s, Font f) { return TextRenderer.MeasureText(g, s, f, new Size(10000, 100), TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width; }

        static GraphicsPath Round(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
        void Fill(Graphics g, Color c, RectangleF r, float rad)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Round(r, rad)) using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
            g.SmoothingMode = SmoothingMode.Default;
        }
        static string G(int code) { return ((char)code).ToString(); }

        bool Zone(string key, Rectangle r, string tipText, Action a)
        {
            hits.Add(new Hit { Key = key, R = r, Tip = tipText, Do = a });
            return hover == key;
        }

        void Button(Graphics g, bool draw, string key, Rectangle r, string icon, string label, bool enabled, bool on, Action a)
        {
            bool h = enabled && Zone(key, r, null, a);
            if (!draw) return;
            Fill(g, L.Border, r, Px(4));
            Rectangle i = Rectangle.Inflate(r, -1, -1);
            Fill(g, on ? L.Accent : h ? L.Sel : L.Button, i, Px(3));
            Color c = !enabled ? L.Border : on ? Color.White : L.Text;
            if (icon == null) { Str(g, label, small, c, r, Center1); return; }
            int gap = Px(6), iw = Wide(g, icon, glyphSmall), tw = Wide(g, label, small), x = r.X + (r.Width - iw - gap - tw) / 2;
            Str(g, icon, glyphSmall, c, new Rectangle(x, r.Y, iw + 2, r.Height), Left1 & ~TextFormatFlags.EndEllipsis);
            Str(g, label, small, c, new Rectangle(x + iw + gap, r.Y, tw + 4, r.Height), Left1 & ~TextFormatFlags.EndEllipsis);
        }

        static string Nice(string n, bool fan)
        {
            switch (n)
            {
                case "cpu": return fan ? "CPU-Lüfter" : "CPU";
                case "gpu": return fan ? "Grafiklüfter" : "Grafikkarte";
                case "nvme": return "SSD";
                case "vrm": return "CPU-Strom (VRM)";
                case "pch": return "Chipsatz";
                case "board": return "Mainboard";
                case "sys1": return "Gehäuselüfter";
                case "sys2": return "Gehäuselüfter 2";
                default: return n;
            }
        }

        void ProfileIcon(Graphics g, string icon, Color c, Rectangle r)
        {
            int code = icon == "speedometer-symbolic" ? 0xEC49 : icon == "audio-volume-low-symbolic" ? 0xE993 : icon == "applications-games-symbolic" ? 0xE7FC : icon == "temperature-warm-symbolic" ? 0xE9CA : 0;
            if (icon == "arrow-up-double-symbolic")
            {
                int o = Px(4);
                Str(g, G(0xE70E), glyph, c, new Rectangle(r.X, r.Y - o, r.Width, r.Height), Center1);
                Str(g, G(0xE70E), glyph, c, new Rectangle(r.X, r.Y + o, r.Width, r.Height), Center1);
            }
            else if (code != 0) Str(g, G(code), glyph, c, r, Center1);
            else
                using (GraphicsPath p = Look.FanPath()) using (Matrix m = new Matrix()) using (SolidBrush b = new SolidBrush(c))
                {
                    float s = Px(22) / 24f;
                    m.Translate(r.X + (r.Width - Px(22)) / 2f, r.Y + (r.Height - Px(22)) / 2f);
                    m.Scale(s, s);
                    p.Transform(m);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(b, p);
                    g.SmoothingMode = SmoothingMode.Default;
                }
        }

        void Bar(Graphics g, int y, int width, string name, double part, string value, Color c)
        {
            int m = Px(16), h = Px(24), x = m + Px(132), w = width - x - m - Px(76);
            Str(g, name, text, L.Text, new Rectangle(m, y, Px(130), h), Left1);
            Rectangle t = new Rectangle(x, y + h / 2 - Px(2), w, Px(5));
            Fill(g, L.Track, t, Px(3));
            Fill(g, L.Accent, new RectangleF(t.X, t.Y, (float)(w * Math.Max(0, Math.Min(1, part))), t.Height), Px(3));
            Str(g, value, text, c, new Rectangle(width - m - Px(110), y, Px(110), h), Right1);
        }

        void Line(Graphics g, bool draw, ref int y, int width)
        {
            y += Px(6);
            if (draw) using (Pen p = new Pen(L.Border)) g.DrawLine(p, Px(16), y, width - Px(16), y);
            y += Px(7);
        }

        int Render(Graphics g, int width, bool draw)
        {
            hits = new List<Hit>();
            int m = Px(16), y = -scroll, inner = width - 2 * m;

            // Header
            if (draw)
            {
                Str(g, "Lüfter", head, L.Text, new Rectangle(m, y, Px(100), Px(42)), Left1);
                if (S != null) Str(g, S.ModeText(), text, S.Hot ? L.Red : S.Mode != "auto" ? L.Yellow : L.Dim, new Rectangle(m + Px(90), y, inner - Px(90), Px(42)), Right1);
            }
            y += Px(38);
            Line(g, draw, ref y, width);

            if (S == null) y = NoConnection(g, draw, y, width);
            else
            {
                y = AutomationRow(g, draw, y, width);
                foreach (Prof p in S.Profiles) y = ProfileRow(g, draw, y, width, p);
                y = BoostRow(g, draw, y + Px(8), width);
                y = RuleRows(g, draw, y + Px(4), width);
            }
            bool form = S != null && RulesOpen && Adding;
            from.Visible = to.Visible = form && Kind == 0;
            prog.Visible = form && Kind == 1;

            if (CmdErr != "")
            {
                int h = Tall(g, CmdErr, small, inner);
                if (draw) Str(g, CmdErr, small, L.Red, new Rectangle(m, y + Px(4), inner, h), Wrap);
                y += h + Px(8);
            }
            if (S != null)
            {
                Line(g, draw, ref y, width);
                foreach (Sens s in S.Sensors)
                {
                    if (draw) Bar(g, y, width, Nice(s.Name, false), s.Temp.HasValue ? (s.Temp.Value - 20) / (s.Crit - 20) : 0, Snapshot.Deg(s), s.Temp.HasValue && s.Temp.Value >= s.Crit - 8 ? L.Red : L.Text);
                    y += Px(25);
                }
                y += Px(8);
                foreach (FanInfo f in S.Fans)
                {
                    string v = f.Released ? "Automatik" : f.Unit == "RPM" && f.Feedback.HasValue ? f.Feedback.Value + " RPM" : f.Pct + " %";
                    if (draw) Bar(g, y, width, Nice(f.Name, true), f.Released ? 0 : f.Pct / 100, v, L.Text);
                    y += Px(25);
                }
                y += Px(8);
            }
            return y + Px(4) + scroll;
        }

        int NoConnection(Graphics g, bool draw, int y, int width)
        {
            int m = Px(16), inner = width - 2 * m;
            y += Px(14);
            if (draw)
            {
                Str(g, G(0xE7BA), glyph, L.Yellow, new Rectangle(m, y, inner, Px(28)), Center1);
                Str(g, "Keine Verbindung zu fanctl", bold, L.Text, new Rectangle(m, y + Px(32), inner, Px(24)), Center1);
            }
            y += Px(60);
            int h = Tall(g, Err, small, inner);
            if (draw) Str(g, Err, small, L.Dim, new Rectangle(m, y, inner, h), Wrap | TextFormatFlags.HorizontalCenter);
            y += h + Px(14);
            Button(g, draw, "start", new Rectangle((width - Px(160)) / 2, y, Px(160), Px(30)), null, "Dienst starten", true, false, startService);
            return y + Px(46);
        }

        int AutomationRow(Graphics g, bool draw, int y, int width)
        {
            int m = Px(16), tx = m + Px(38), tw = width - tx - m - Px(54);
            string s = S.AutoText();
            int h = Tall(g, s, small, tw), row = Px(20) + h + Px(12);
            Rectangle sw = new Rectangle(width - m - Px(40), y + (row - Px(20)) / 2, Px(40), Px(20));
            bool hov = Zone("automation", Rectangle.Inflate(sw, Px(6), Px(6)), S.Automation ? "Automatik ausschalten" : "Automatik einschalten", delegate { send("automation " + (S.Automation ? "off" : "on")); });
            if (draw)
            {
                Str(g, G(0xE916), glyph, L.Text, new Rectangle(m, y, Px(28), row), Center1);
                Str(g, "Automatik", bold, L.Text, new Rectangle(tx, y + Px(4), tw, Px(20)), Left1);
                Str(g, s, small, L.Dim, new Rectangle(tx, y + Px(24), tw, h), Wrap);
                Fill(g, S.Automation ? L.Accent : L.Dim, sw, Px(10));
                if (!S.Automation) Fill(g, hov ? L.Hover : L.Back, Rectangle.Inflate(sw, -1, -1), Px(9));
                int d = Px(12);
                Fill(g, S.Automation ? Color.White : L.Dim, new Rectangle(S.Automation ? sw.Right - d - Px(4) : sw.X + Px(4), sw.Y + (sw.Height - d) / 2, d, d), d / 2f);
            }
            return y + row + Px(6);
        }

        int ProfileRow(Graphics g, bool draw, int y, int width, Prof p)
        {
            int m = Px(16), tx = m + Px(38), tw = width - tx - m - Px(28);
            bool cur = p.Id == S.Profile;
            int h = p.Desc == "" ? 0 : Tall(g, p.Desc, small, tw), row = Px(20) + h + Px(14);
            Rectangle r = new Rectangle(m - Px(8), y, width - 2 * m + Px(16), row);
            string id = p.Id;
            bool hov = Zone("profile:" + id, r, null, delegate { if (id == S.Profile) return; Busy = id; Invalidate(); send("profile " + id); });
            if (draw)
            {
                if (cur || hov) Fill(g, cur ? L.Sel : L.Hover, r, Px(5));
                ProfileIcon(g, p.Icon, L.Text, new Rectangle(m, y, Px(28), row));
                Str(g, p.Label, cur ? bold : text, L.Text, new Rectangle(tx, y + Px(5), tw, Px(20)), Left1);
                if (h > 0) Str(g, p.Desc, small, L.Dim, new Rectangle(tx, y + Px(25), tw, h), Wrap);
                string mark = Busy == id && !cur ? G(0xE712) : cur ? G(0xE73E) : "";
                Str(g, mark, glyphSmall, L.Text, new Rectangle(width - m - Px(22), y, Px(20), row), Center1);
            }
            return y + row + Px(2);
        }

        int BoostRow(Graphics g, bool draw, int y, int width)
        {
            int m = Px(16), gap = Px(6), w = (width - 2 * m - 2 * gap) / 3, h = Px(30);
            bool stop = S.Mode == "boost" || S.Mode == "manual";
            Button(g, draw, "boost30", new Rectangle(m, y, w, h), G(0xE945), "Boost 30 s", true, false, delegate { send("boost 30"); });
            Button(g, draw, "boost300", new Rectangle(m + w + gap, y, w, h), null, "5 min", true, false, delegate { send("boost 300"); });
            Button(g, draw, "stop", new Rectangle(m + 2 * (w + gap), y, width - 2 * m - 2 * (w + gap), h), G(0xE71A), "Stopp", stop, false, delegate { send("auto"); });
            return y + h;
        }

        void Small(Graphics g, bool draw, string key, Rectangle r, int icon, string tipText, Color c, bool enabled, Action a)
        {
            bool hov = enabled && Zone(key, r, tipText, a);
            if (!draw) return;
            if (hov) Fill(g, L.Sel, r, Px(4));
            Str(g, G(icon), glyphSmall, enabled ? c : L.Border, r, Center1);
        }

        int RuleRows(Graphics g, bool draw, int y, int width)
        {
            int m = Px(16), inner = width - 2 * m, h = Px(32);
            Rectangle r = new Rectangle(m - Px(8), y, inner + Px(16), h);
            bool hov = Zone("rules", r, null, delegate { RulesOpen = !RulesOpen; Adding = false; Relayout(); });
            if (draw)
            {
                if (hov) Fill(g, L.Hover, r, Px(5));
                Str(g, G(RulesOpen ? 0xE70E : 0xE70D), glyphSmall, L.Text, new Rectangle(m, y, Px(28), h), Center1);
                Str(g, "Automatik-Regeln (" + S.Rules.Count + ")", text, L.Text, new Rectangle(m + Px(38), y, inner - Px(38), h), Left1);
            }
            y += h;
            if (!RulesOpen) return y;

            if (S.Rules.Count == 0)
            {
                if (draw) Str(g, "Noch keine Regeln – unten eine anlegen.", text, L.Dim, new Rectangle(m, y, inner, h), Left1);
                y += h;
            }
            for (int i = 0; i < S.Rules.Count; i++)
            {
                RuleInfo x = S.Rules[i];
                bool active = S.Automation && S.AutoRule == i;
                string s = Snapshot.RuleText(x) + "  →  " + S.Label(x.Profile), k = ":" + (i + 1) + s, n = (i + 1).ToString();
                int b = Px(26), bx = width - m - 3 * b + Px(5), by = y + (h - b) / 2;
                Small(g, draw, "up" + k, new Rectangle(bx, by, b, b), 0xE70E, "Höherer Rang", L.Text, i > 0, delegate { send("rule up " + n); });
                Small(g, draw, "down" + k, new Rectangle(bx + b, by, b, b), 0xE70D, "Niedrigerer Rang", L.Text, i < S.Rules.Count - 1, delegate { send("rule down " + n); });
                Small(g, draw, "del" + k, new Rectangle(bx + 2 * b, by, b, b), 0xE74D, "Regel löschen", L.Red, true, delegate { send("rule del " + n); });
                if (draw)
                {
                    Str(g, n + ".", text, L.Dim, new Rectangle(m, y, Px(20), h), Left1);
                    Str(g, G(x.Time ? 0xE823 : 0xE9F5), glyphSmall, L.Text, new Rectangle(m + Px(18), y, Px(20), h), Center1);
                    Str(g, s, active ? bold : text, active ? L.Green : L.Text, new Rectangle(m + Px(44), y, bx - m - Px(46), h), Left1);
                }
                y += h;
            }
            y += Px(4);
            if (!Adding)
            {
                Button(g, draw, "add", new Rectangle(m, y, Px(130), Px(28)), G(0xE710), "Neue Regel", true, false, delegate { Adding = true; Kind = 0; prog.Text = ""; Relayout(); });
                y += Px(36);
            }
            else y = RuleForm(g, draw, y, width);

            string hint = Adding && Kind == 1
                ? "Name wie im Task-Manager unter „Details“, z. B. cs2.exe. * steht für beliebige Zeichen, @steam für jedes Steam-Spiel."
                : "Die erste passende Regel gewinnt. Passt keine, gilt das von Hand gewählte Profil. Wer ein Profil anklickt, während eine Regel aktiv ist, pausiert die Automatik.";
            int th = Tall(g, hint, small, inner);
            if (draw) Str(g, hint, small, L.Dim, new Rectangle(m, y, inner, th), Wrap);
            return y + th + Px(4);
        }

        static readonly Regex Hm = new Regex("^([01]?[0-9]|2[0-3]):[0-5][0-9]$"), Name1 = new Regex("^[^\\s\"\\\\]{1,64}$");
        bool Valid() { return Kind == 0 ? Hm.IsMatch(from.Text.Trim()) && Hm.IsMatch(to.Text.Trim()) : Name1.IsMatch(prog.Text.Trim()); }

        void AddRule()
        {
            string p = S.Profiles[Math.Min(prof, S.Profiles.Count - 1)].Id;
            send(Kind == 0 ? "rule add time " + from.Text.Trim() + " " + to.Text.Trim() + " " + p + new[] { "", " mon-fri", " sat-sun" }[days] : "rule add program " + prog.Text.Trim() + " " + p);
            Adding = false;
            Relayout();
        }

        /// A row of choices; returns the y below it.
        int Choice(Graphics g, bool draw, int y, int width, string label, string key, IList<string> opts, int sel, Action<int> pick)
        {
            int m = Px(16), x0 = m + Px(76), x = x0, h = Px(28);
            if (draw) Str(g, label, text, L.Text, new Rectangle(m, y, Px(76), h), Left1);
            for (int i = 0; i < opts.Count; i++)
            {
                int n = i, w = Wide(g, opts[i], small) + Px(20);
                if (x > x0 && x + w > width - m) { x = x0; y += h + Px(4); }
                Button(g, draw, key + i, new Rectangle(x, y, w, h), null, opts[i], true, i == sel, delegate { pick(n); Relayout(); });
                x += w + Px(4);
            }
            return y + h + Px(6);
        }

        void Place(Graphics g, bool draw, TextBox b, int x, int y, int w)
        {
            Rectangle r = new Rectangle(x, y, w, Px(28));
            if (draw) { Fill(g, L.Border, r, Px(4)); Fill(g, L.Track, Rectangle.Inflate(r, -1, -1), Px(3)); }
            Rectangle i = new Rectangle(x + Px(8), y + (r.Height - b.PreferredHeight) / 2, w - Px(16), b.PreferredHeight);
            if (b.Bounds != i) b.Bounds = i;
        }

        int RuleForm(Graphics g, bool draw, int y, int width)
        {
            int m = Px(16), x = m + Px(76);
            y = Choice(g, draw, y, width, "Wann", "kind", new[] { "Uhrzeit", "Programm läuft" }, Kind, delegate(int i) { Kind = i; });
            if (Kind == 0)
            {
                if (draw) { Str(g, "Von", text, L.Text, new Rectangle(m, y, Px(76), Px(28)), Left1); Str(g, "bis", text, L.Text, new Rectangle(x + Px(72), y, Px(36), Px(28)), Center1); }
                Place(g, draw, from, x, y, Px(72));
                Place(g, draw, to, x + Px(108), y, Px(72));
                y += Px(34);
                y = Choice(g, draw, y, width, "Tage", "days", new[] { "Täglich", "Mo–Fr", "Sa–So" }, days, delegate(int i) { days = i; });
            }
            else
            {
                if (draw) Str(g, "Name", text, L.Text, new Rectangle(m, y, Px(76), Px(28)), Left1);
                Place(g, draw, prog, x, y, width - m - x);
                y += Px(34);
            }
            y = Choice(g, draw, y, width, "Profil", "prof", S.Profiles.ConvertAll(delegate(Prof p) { return p.Label; }), prof, delegate(int i) { prof = i; });
            Button(g, draw, "ok", new Rectangle(x, y, Px(120), Px(28)), G(0xE710), "Hinzufügen", Valid(), false, AddRule);
            Button(g, draw, "cancel", new Rectangle(x + Px(126), y, Px(100), Px(28)), null, "Abbrechen", true, false, delegate { Adding = false; Relayout(); });
            return y + Px(36);
        }
    }

    // ───────────────────────────── Tray icon ─────────────────────────────

    sealed class Tray : ApplicationContext
    {
        readonly NotifyIcon icon = new NotifyIcon();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 5000 };
        readonly SynchronizationContext ui;
        readonly Popup pop;
        string iconKey = "";
        bool busy;
        double errAt;

        public Tray(EventWaitHandle show, bool open)
        {
            pop = new Popup(Send, StartService);
            IntPtr force = pop.Handle; // creates the window and with it the UI synchronisation context
            ui = SynchronizationContext.Current;
            ContextMenu menu = new ContextMenu();
            menu.MenuItems.Add(new MenuItem("Öffnen", delegate { Open(); }) { DefaultItem = true });
            menu.MenuItems.Add(new MenuItem("Boost 30 s", delegate { Send("boost 30"); }));
            menu.MenuItems.Add("-");
            menu.MenuItems.Add(new MenuItem("Beenden", delegate { icon.Visible = false; ExitThread(); }));
            icon.ContextMenu = menu;
            icon.MouseClick += delegate(object o, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Middle) Send("boost 30");
                // The click that closes the popup must not open it again.
                else if (e.Button == MouseButtons.Left && !pop.Visible && Clock.Now - pop.HiddenAt > 0.3) Open();
            };
            pop.VisibleChanged += delegate { timer.Interval = pop.Visible ? 1500 : 5000; if (pop.Visible) Refresh(); };
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Update();
            icon.Visible = true;
            ThreadPool.RegisterWaitForSingleObject(show, delegate { ui.Post(delegate { Open(); }, null); }, null, -1, false);
            if (open) Open(); else Refresh();
        }

        void Open() { if (!pop.Visible) pop.Open(); }

        void Refresh()
        {
            if (busy) return;
            busy = true;
            string cmd = pop.Visible ? "json" : "json brief";
            ThreadPool.QueueUserWorkItem(delegate
            {
                Snapshot s = null;
                string err = "";
                try { s = new Snapshot(Client.Request(Client.Pipe(), cmd, 2000)); }
                catch (FanctlException) { err = "Der Dienst fanctl läuft nicht oder ist nicht erreichbar. Die Lüfter regelt solange das BIOS bzw. der Grafiktreiber."; }
                catch (Exception e)
                {
                    if (!(e is FormatException || e is KeyNotFoundException || e is InvalidCastException || e is IndexOutOfRangeException || e is NullReferenceException)) throw;
                    err = "Ungültige Antwort vom Dienst.";
                }
                ui.Post(delegate { busy = false; pop.S = s; pop.Err = err; Update(); }, null);
            });
        }

        void Send(string cmd)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = "";
                try
                {
                    string r = Client.Request(Client.Pipe(), cmd, 3000);
                    if (r.StartsWith("Error: ", StringComparison.Ordinal)) err = r.Substring(7).Trim();
                }
                catch (FanctlException e) { err = e.Message; }
                ui.Post(delegate { pop.CmdErr = err; errAt = Clock.Now; pop.Busy = ""; Refresh(); }, null);
            });
        }

        void StartService()
        {
            try { Process.Start(new ProcessStartInfo(Environment.SystemDirectory + "\\sc.exe", "start fanctl") { Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }).Dispose(); }
            catch (System.ComponentModel.Win32Exception) { } // declined
        }

        void Update()
        {
            Snapshot s = pop.S;
            Look l = Look.Current();
            Sens cpu = s == null ? null : s.Sensor("cpu");
            string t = cpu == null || !cpu.Temp.HasValue ? null : Math.Round(cpu.Temp.Value).ToString();
            Color c = s == null ? l.Dim : s.Hot ? l.Red : s.Loud ? l.Yellow : l.Text;
            string key = t + c.ToArgb();
            if (key != iconKey)
            {
                iconKey = key;
                Icon old = icon.Icon;
                icon.Icon = Look.TrayIcon(t, c, SystemInformation.SmallIconSize);
                if (old != null) old.Dispose();
            }
            string tipText = s == null ? "Lüfter: keine Verbindung" : "Lüfter: " + s.Label(s.Profile) + (s.ModeText() == "" ? "" : " · " + s.ModeText()) + "\nCPU " + Snapshot.Deg(cpu) + " · Grafik " + Snapshot.Deg(s.Sensor("gpu"));
            if (tipText.Length > 63) tipText = tipText.Substring(0, 63);
            if (icon.Text != tipText) icon.Text = tipText;
            if (pop.CmdErr != "" && Clock.Now - errAt > 8) pop.CmdErr = "";
            if (pop.Visible) pop.Relayout();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); icon.Dispose(); pop.Dispose(); }
            base.Dispose(disposing);
        }
    }

    static class TrayProgram
    {
        [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

        [STAThread]
        static void Main(string[] args)
        {
            bool first;
            using (EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\fanctl-tray", out first))
            {
                // Started a second time (Start menu): let the running one open its popup.
                if (!first) { AllowSetForegroundWindow(-1); show.Set(); return; }
                Application.Run(new Tray(show, Array.IndexOf(args, "--tray") < 0));
            }
        }
    }
}
