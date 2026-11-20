// PC Drop notifier: clean notification cards in the top-left corner.
// A card appears as soon as a transfer starts (progress bar, pulsing placeholders), photos and
// video frames pop in as they arrive (shown whole, never cropped: the card takes the photo's
// shape), then the card waits a moment and slowly fades and blurs away.
// Hover keeps a card (and rescues one that is fading). Click opens, right-click reveals.
//
// server.js keeps one instance running and writes one JSON object per line on stdin:
//   {"op":"progress","id","kind","name","index","count","fraction","source"}
//   {"op":"file","id","kind","path","thumb"}        a file of the batch finished; thumb = in-memory
//                                                  JPEG (data: URI) for formats WIC can't decode
//   {"op":"done"|"show","id","fb","kind","title","subtitle","source","path","folder","url",
//    "opener","images","count"}
//   {"op":"fail","id","title","subtitle"}
//   {"op":"status","name","version","folder","devices","tailscale"}   for the tray icon's menu
// When a full-screen app/game is in front it answers "SKIP <fb>" on stdout instead of drawing,
// and the server falls back to a normal Windows notification.
// The tray icon (next to the clock) lives here too: it shows PC Drop is running, and its
// "Enviar al iPhone…" answers "SEND [paths]" on stdout.
//
// Built with the C# 5 compiler that ships with Windows (build-notifier.ps1). No SDK needed.
//   notifier.exe [--theme dark|light|auto]
//   notifier.exe --send [files]           Start menu entry: pick files (if none given) and queue
//                                         them for the iPhone through the running server
//   notifier.exe --preview out.png        renders sample cards to a PNG
//   notifier.exe --tray-preview out.png   renders the tray menu to a PNG
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace PCDrop
{
    public class Msg
    {
        public string Op = "show", Id = "", Fb, Kind = "file", Title = "", Subtitle = "", Source, Path, Folder, Url, Name, Opener, Thumb;
        public string Version, Tailscale;
        public List<string> Images = new List<string>();
        public List<string> Devices = new List<string>();
        public int Count = 1, Index;
        public double Fraction;

        public static Msg Parse(string json)
        {
            var serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 64 * 1024 * 1024;
            var d = serializer.Deserialize<Dictionary<string, object>>(json);
            var m = new Msg();
            m.Op = Str(d, "op") ?? "show";
            m.Id = Str(d, "id") ?? "";
            m.Fb = Str(d, "fb");
            m.Kind = Str(d, "kind") ?? "file";
            m.Title = Str(d, "title") ?? "";
            m.Subtitle = Str(d, "subtitle") ?? "";
            m.Source = Str(d, "source");
            m.Path = Str(d, "path");
            m.Folder = Str(d, "folder");
            m.Url = Str(d, "url");
            m.Name = Str(d, "name");
            m.Opener = Str(d, "opener");
            m.Thumb = Str(d, "thumb");
            m.Version = Str(d, "version");
            m.Tailscale = Str(d, "tailscale");
            object v;
            if (d.TryGetValue("count", out v) && v != null) m.Count = Math.Max(1, Convert.ToInt32(v));
            if (d.TryGetValue("index", out v) && v != null) m.Index = Convert.ToInt32(v);
            if (d.TryGetValue("fraction", out v) && v != null) m.Fraction = Convert.ToDouble(v);
            AddAll(d, "images", m.Images);
            AddAll(d, "devices", m.Devices);
            return m;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        static void AddAll(Dictionary<string, object> d, string key, List<string> into)
        {
            object v;
            if (!d.TryGetValue(key, out v) || !(v is IEnumerable) || v is string) return;
            foreach (object o in (IEnumerable)v)
            {
                if (o != null) into.Add(o.ToString());
            }
        }

        // Kinds that show a picture area (photos and video frames).
        public bool IsVisual
        {
            get { return Kind == "photo" || Kind == "photos" || Kind == "video" || Kind == "videos"; }
        }

        public TimeSpan Hold
        {
            get
            {
                if (IsVisual) return TimeSpan.FromSeconds(Count > 1 ? 3.8 : 3.4);
                return TimeSpan.FromSeconds(2.8);
            }
        }
    }

    public class Palette
    {
        public static string Theme = "dark"; // dark | light | auto (follow Windows)
        public Brush Surface, Edge, Primary, Secondary, Faint, CloseFill, Track, Placeholder, Accent;
        public double Shadow;

        public static Palette Current()
        {
            if (Theme == "light") return For(true);
            if (Theme == "auto") return For(SystemUsesLightTheme());
            return For(false);
        }

        public static Palette For(bool light)
        {
            var p = new Palette();
            p.Accent = Solid(0xFF0A84FF);
            if (light)
            {
                p.Surface = Gradient(0xF7FFFFFF, 0xF2F5F5F7);
                p.Edge = Solid(0x17000000);
                p.Primary = Solid(0xFF1C1C1E);
                p.Secondary = Solid(0xA63C3C43);
                p.Faint = Solid(0x803C3C43);
                p.CloseFill = Solid(0x14000000);
                p.Track = Solid(0x14000000);
                p.Placeholder = Solid(0x12000000);
                p.Shadow = 0.20;
            }
            else
            {
                p.Surface = Gradient(0xF22B2B2F, 0xF21E1E21);
                p.Edge = Solid(0x24FFFFFF);
                p.Primary = Solid(0xFFFFFFFF);
                p.Secondary = Solid(0xB3EBEBF5);
                p.Faint = Solid(0x80EBEBF5);
                p.CloseFill = Solid(0x2EFFFFFF);
                p.Track = Solid(0x26FFFFFF);
                p.Placeholder = Solid(0x1FFFFFFF);
                p.Shadow = 0.45;
            }
            return p;
        }

        static bool SystemUsesLightTheme()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = key != null ? key.GetValue("AppsUseLightTheme") : null;
                    return v is int && (int)v == 1;
                }
            }
            catch { return false; }
        }

        public static Color Argb(uint v)
        {
            return Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }

        public static Brush Solid(uint v) { return new SolidColorBrush(Argb(v)); }

        static Brush Gradient(uint top, uint bottom)
        {
            return new LinearGradientBrush(Argb(top), Argb(bottom), 90);
        }
    }

    static class Native
    {
        [DllImport("shell32.dll")]
        static extern int SHQueryUserNotificationState(out int state);

        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hWnd, int index);

        [DllImport("user32.dll")]
        static extern int SetWindowLong(IntPtr hWnd, int index, int value);

        const int GWL_EXSTYLE = -20;
        const int WS_EX_TOOLWINDOW = 0x80;
        const int WS_EX_NOACTIVATE = 0x08000000;

        // Full-screen game, video or presentation in front: don't draw over it.
        public static bool FullScreenInFront()
        {
            int state;
            if (SHQueryUserNotificationState(out state) != 0) return false;
            return state == 2 || state == 3 || state == 4; // QUNS_BUSY, QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE
        }

        // Never steals focus, never shows in Alt+Tab or the taskbar.
        public static void MakeQuiet(Window w)
        {
            IntPtr hwnd = new WindowInteropHelper(w).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        // Windows 11 look for the tray menu: rounded corners and a thin border (ignored on Windows 10).
        public static void RoundPopup(IntPtr hwnd, Drawing.Color border)
        {
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref round, 4); // DWMWA_WINDOW_CORNER_PREFERENCE
            int colorref = border.R | (border.G << 8) | (border.B << 16);
            DwmSetWindowAttribute(hwnd, 34, ref colorref, 4); // DWMWA_BORDER_COLOR
        }
    }

    // ---------- Tray icon ----------
    // Shows that PC Drop is running and gives it a visible entry point next to the clock.
    // Click (left or right) opens the menu.
    public class Tray : IDisposable
    {
        readonly WinForms.NotifyIcon icon;
        readonly WinForms.ContextMenuStrip menu = new WinForms.ContextMenuStrip();
        readonly WinForms.ToolStripLabel header = new WinForms.ToolStripLabel("PC Drop");
        readonly WinForms.ToolStripLabel state = new WinForms.ToolStripLabel("Iniciando…");
        readonly WinForms.ToolStripMenuItem send = new WinForms.ToolStripMenuItem("Enviar al iPhone…");
        readonly WinForms.ToolStripMenuItem clip = new WinForms.ToolStripMenuItem("Enviar portapapeles al iPhone");
        readonly WinForms.ToolStripMenuItem open = new WinForms.ToolStripMenuItem("Abrir carpeta de recibidos");
        readonly WinForms.ToolStripMenuItem copy = new WinForms.ToolStripMenuItem("Tailscale no conectado");
        readonly TextWriter output;
        readonly HotKey hotKey;
        string folder, tailscale;

        public Tray(TextWriter output, bool visible)
        {
            this.output = output;
            menu.Renderer = new DarkMenu();
            menu.ShowImageMargin = false;
            menu.Font = new Drawing.Font("Segoe UI", 9.75f);
            menu.Padding = new WinForms.Padding(0, 6, 0, 6);
            menu.HandleCreated += (s, e) => Native.RoundPopup(menu.Handle, DarkMenu.Line);

            header.Font = new Drawing.Font("Segoe UI Semibold", 10.5f);
            header.Margin = new WinForms.Padding(10, 2, 24, 0);
            state.Tag = DarkMenu.DimTag;
            state.Margin = new WinForms.Padding(10, 0, 24, 6);
            send.Font = new Drawing.Font("Segoe UI Semibold", 9.75f);
            foreach (var item in new[] { send, clip, open, copy }) item.Padding = new WinForms.Padding(2, 5, 2, 5);
            clip.ShortcutKeyDisplayString = "Ctrl+Alt+C";
            clip.ShowShortcutKeys = true;
            copy.Tag = DarkMenu.DimTag;
            copy.Enabled = false;

            send.Click += (s, e) => PickAndSend();
            clip.Click += (s, e) => SendClipboard();
            open.Click += (s, e) => OpenFolder();
            copy.Click += (s, e) => CopyAddress();

            menu.Items.AddRange(new WinForms.ToolStripItem[] {
                header, state, new WinForms.ToolStripSeparator(), send, clip, open, new WinForms.ToolStripSeparator(), copy,
            });

            if (!visible) return;
            hotKey = new HotKey(SendClipboard);
            if (!hotKey.Registered)
            {
                clip.ShortcutKeyDisplayString = "";
                output.WriteLine("HOTKEY busy"); // another program already uses Ctrl+Alt+C
            }
            icon = new WinForms.NotifyIcon();
            icon.Icon = MakeIcon();
            icon.Text = "PC Drop";
            icon.ContextMenuStrip = menu;
            icon.MouseUp += (s, e) =>
            {
                if (e.Button != WinForms.MouseButtons.Left) return;
                // Same as a right click: NotifyIcon's own ShowContextMenu also brings the menu to front.
                var show = typeof(WinForms.NotifyIcon).GetMethod("ShowContextMenu",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (show != null) show.Invoke(icon, null);
            };
            icon.Visible = true;
        }

        public void Update(Msg m)
        {
            folder = m.Folder;
            tailscale = m.Tailscale;
            string name = string.IsNullOrEmpty(m.Name) ? "PC Drop" : m.Name;
            header.Text = name;

            var names = new List<string>();
            foreach (string d in m.Devices)
            {
                if (!names.Contains(d)) names.Add(d);
            }
            state.Text = names.Count == 0
                ? "Activo · ningún iPhone emparejado"
                : "Activo · " + string.Join(", ", names) + (names.Count == 1 ? " emparejado" : " emparejados");

            bool ts = !string.IsNullOrEmpty(tailscale);
            copy.Text = ts ? "Copiar IP de Tailscale (" + tailscale + ")" : "Tailscale no conectado";
            copy.Enabled = ts;
            copy.Tag = ts ? null : DarkMenu.DimTag;

            if (icon != null)
            {
                string tip = "PC Drop · " + name;
                icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            }
        }

        void PickAndSend()
        {
            string[] files = Picker.Choose();
            if (files == null || files.Length == 0) return;
            output.WriteLine("SEND " + new JavaScriptSerializer().Serialize(files));
        }

        // Menu item or Ctrl+Alt+C: whatever was copied goes to the iPhone.
        void SendClipboard()
        {
            output.WriteLine("CLIP " + ClipboardGrab.Read());
        }

        void OpenFolder()
        {
            try
            {
                if (!string.IsNullOrEmpty(folder)) Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch { }
        }

        void CopyAddress()
        {
            try
            {
                if (!string.IsNullOrEmpty(tailscale)) Clipboard.SetText(tailscale);
            }
            catch { }
        }

        static Drawing.Icon MakeIcon()
        {
            try
            {
                string png = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.png");
                Drawing.Size size = WinForms.SystemInformation.SmallIconSize;
                using (var src = new Drawing.Bitmap(png))
                using (var bmp = new Drawing.Bitmap(size.Width, size.Height))
                {
                    using (var g = Drawing.Graphics.FromImage(bmp))
                    {
                        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.HighQuality;
                        g.DrawImage(src, 0, 0, size.Width, size.Height);
                    }
                    return Drawing.Icon.FromHandle(bmp.GetHicon());
                }
            }
            catch
            {
                return Drawing.SystemIcons.Application;
            }
        }

        // For checking the design: the menu with sample data, drawn to a PNG.
        public static int Preview(string outPath)
        {
            var tray = new Tray(null, false);
            var m = new Msg();
            m.Name = "PC de Lluc";
            m.Folder = @"C:\Users\Public\Downloads";
            m.Tailscale = "100.64.0.1";
            m.Devices.Add("iPhone");
            tray.Update(m);
            tray.menu.Items[3].Select();
            Drawing.Size size = tray.menu.GetPreferredSize(Drawing.Size.Empty);
            tray.menu.Size = size;
            using (var bmp = new Drawing.Bitmap(size.Width, size.Height))
            {
                tray.menu.DrawToBitmap(bmp, new Drawing.Rectangle(Drawing.Point.Empty, size));
                bmp.Save(outPath, Drawing.Imaging.ImageFormat.Png);
            }
            return 0;
        }

        public void Dispose()
        {
            if (hotKey != null) hotKey.Dispose();
            if (icon != null)
            {
                icon.Visible = false;
                icon.Dispose();
            }
            menu.Dispose();
        }
    }

    // Dark menu that matches the cards: flat, rounded highlight, soft separators.
    class DarkMenu : WinForms.ToolStripProfessionalRenderer
    {
        public const string DimTag = "dim";
        public static readonly Drawing.Color Back = Drawing.Color.FromArgb(0x26, 0x26, 0x29);
        public static readonly Drawing.Color Hover = Drawing.Color.FromArgb(0x38, 0x38, 0x3D);
        public static readonly Drawing.Color Line = Drawing.Color.FromArgb(0x42, 0x42, 0x47);
        static readonly Drawing.Color Text = Drawing.Color.FromArgb(0xF5, 0xF5, 0xF7);
        static readonly Drawing.Color Dim = Drawing.Color.FromArgb(0x9A, 0x9A, 0xA2);

        public DarkMenu() : base(new Colors())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(WinForms.ToolStripRenderEventArgs e)
        {
            using (var b = new Drawing.SolidBrush(Back)) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(WinForms.ToolStripRenderEventArgs e)
        {
            // DWM draws the (rounded) border on Windows 11.
        }

        protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            var r = new Drawing.Rectangle(4, 0, e.Item.Width - 8, e.Item.Height);
            e.Graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var path = Rounded(r, 5))
            using (var b = new Drawing.SolidBrush(Hover))
                e.Graphics.FillPath(b, path);
        }

        protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
        {
            bool shortcut = e.Text != e.Item.Text; // the "Ctrl+Alt+C" on the right
            e.TextColor = shortcut || (string)e.Item.Tag == DimTag || !e.Item.Enabled ? Dim : Text;
            if (e.Item is WinForms.ToolStripMenuItem && !shortcut)
            {
                // A bit more room on the left than the default without an image margin.
                var r = e.TextRectangle;
                r.X = 14;
                e.TextRectangle = r;
            }
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (var pen = new Drawing.Pen(Line)) e.Graphics.DrawLine(pen, 12, y, e.Item.Width - 12, y);
        }

        static Drawing.Drawing2D.GraphicsPath Rounded(Drawing.Rectangle r, int radius)
        {
            int d = radius * 2;
            var path = new Drawing.Drawing2D.GraphicsPath();
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d - 1, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d - 1, r.Bottom - d - 1, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d - 1, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        class Colors : WinForms.ProfessionalColorTable
        {
            public override Drawing.Color ToolStripDropDownBackground { get { return Back; } }
            public override Drawing.Color MenuBorder { get { return Line; } }
            public override Drawing.Color SeparatorDark { get { return Line; } }
            public override Drawing.Color SeparatorLight { get { return Line; } }
            public override Drawing.Color ImageMarginGradientBegin { get { return Back; } }
            public override Drawing.Color ImageMarginGradientMiddle { get { return Back; } }
            public override Drawing.Color ImageMarginGradientEnd { get { return Back; } }
        }
    }

    // Global Ctrl+Alt+C (works from any app) through a message-only window.
    class HotKey : WinForms.NativeWindow, IDisposable
    {
        [DllImport("user32.dll")]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);

        [DllImport("user32.dll")]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        const int WM_HOTKEY = 0x0312;
        const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
        readonly Action pressed;
        public readonly bool Registered;

        public HotKey(Action pressed)
        {
            this.pressed = pressed;
            var cp = new WinForms.CreateParams();
            cp.Parent = new IntPtr(-3); // HWND_MESSAGE
            CreateHandle(cp);
            Registered = RegisterHotKey(Handle, 1, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x43 /* C */);
        }

        protected override void WndProc(ref WinForms.Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                try { pressed(); }
                catch { }
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                UnregisterHotKey(Handle, 1);
                DestroyHandle();
            }
        }
    }

    // Reads the clipboard into one JSON line for the server:
    //   {"files":[...]}  files copied in Explorer, sent as they are
    //   {"image":path}   a picture (screenshot, copied image) saved as PNG under %TEMP%\PCDrop;
    //                    the server deletes it once the iPhone has it
    //   {"text":"..."}   text or a link: ends up in the iPhone's clipboard
    //   {"empty":true} / {"error":"..."}
    static class ClipboardGrab
    {
        public static string Read()
        {
            var json = new JavaScriptSerializer();
            json.MaxJsonLength = 64 * 1024 * 1024;
            var d = new Dictionary<string, object>();
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Fill(d);
                    break;
                }
                catch (Exception e)
                {
                    // Another app may be holding the clipboard open for a moment.
                    d.Clear();
                    if (attempt < 5) { Thread.Sleep(80); continue; }
                    d["error"] = "No se pudo leer el portapapeles (" + e.Message + ")";
                    break;
                }
            }
            return json.Serialize(d);
        }

        static void Fill(Dictionary<string, object> d)
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = new List<string>();
                foreach (string f in Clipboard.GetFileDropList()) files.Add(f);
                d["files"] = files;
                return;
            }
            string text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            bool hasText = text != null && text.Trim().Length > 0;
            bool hasImage = Clipboard.ContainsData("PNG") || Clipboard.ContainsImage();
            // A copied image often carries its address as text too: the image wins then.
            // Text that comes with a picture of itself (Excel, Word) stays text.
            if (hasImage && (!hasText || LooksLikeUrl(text)))
            {
                d["image"] = SaveImage();
                return;
            }
            if (hasText) d["text"] = text;
            else d["empty"] = true;
        }

        static bool LooksLikeUrl(string text)
        {
            string t = text.Trim();
            return t.IndexOf(' ') < 0 && t.IndexOf('\n') < 0 &&
                (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 t.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 t.StartsWith("data:", StringComparison.OrdinalIgnoreCase));
        }

        static string SaveImage()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PCDrop");
            Directory.CreateDirectory(dir);
            string stem = "Captura " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss");
            string file = System.IO.Path.Combine(dir, stem + ".png");
            for (int n = 2; File.Exists(file); n++) file = System.IO.Path.Combine(dir, stem + " (" + n + ").png");

            // Snipping Tool, browsers... offer real PNG bytes (keeps transparency): use them as they are.
            var png = Clipboard.ContainsData("PNG") ? Clipboard.GetData("PNG") as Stream : null;
            if (png != null)
            {
                using (png)
                using (var outFile = File.Create(file))
                    png.CopyTo(outFile);
                return file;
            }
            using (var img = WinForms.Clipboard.GetImage())
            {
                if (img == null) throw new InvalidOperationException("imagen vacía");
                img.Save(file, Drawing.Imaging.ImageFormat.Png);
            }
            return file;
        }
    }

    // File picker that opens in front even when started from the tray.
    static class Picker
    {
        public static string[] Choose()
        {
            var dlg = new OpenFileDialog();
            dlg.Title = "Enviar al iPhone";
            dlg.Multiselect = true;
            dlg.Filter = "Todos los archivos|*.*";
            var owner = new Window();
            owner.Title = "PC Drop";
            owner.WindowStyle = WindowStyle.None;
            owner.ResizeMode = ResizeMode.NoResize;
            owner.Width = 1;
            owner.Height = 1;
            owner.Left = -32000;
            owner.Top = -32000;
            owner.ShowInTaskbar = true; // so the dialog can be found if it ends up behind something
            try
            {
                owner.Show();
                owner.Activate();
                return dlg.ShowDialog(owner) == true ? dlg.FileNames : null;
            }
            finally
            {
                owner.Close();
            }
        }
    }

    // "PC Drop" in the Start menu: choose files and hand them to the running server.
    static class SendMode
    {
        public static int Run(string[] files)
        {
            if (files.Length == 0) files = Picker.Choose();
            if (files == null || files.Length == 0) return 0;

            string error = Post(files);
            if (error == Unreachable)
            {
                // Not running (e.g. it crashed): start the logon task and try once more.
                try
                {
                    var psi = new ProcessStartInfo("schtasks.exe", "/run /tn \"PC Drop\"");
                    psi.CreateNoWindow = true;
                    psi.UseShellExecute = false;
                    using (var p = Process.Start(psi)) p.WaitForExit(10000);
                    Thread.Sleep(3000);
                    error = Post(files);
                }
                catch { }
            }
            if (error == null) return 0;
            if (error == Unreachable) error = "PC Drop no está en marcha. Cierra sesión y vuelve a entrar, o reinicia el PC.";
            MessageBox.Show(error, "PC Drop", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }

        const string Unreachable = "unreachable";

        static string Post(string[] files)
        {
            var json = new JavaScriptSerializer();
            Dictionary<string, object> cfg;
            try
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                cfg = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(System.IO.Path.Combine(dir, "config.json")));
            }
            catch
            {
                return "No encuentro config.json junto a notifier.exe. Vuelve a ejecutar install.ps1.";
            }
            object port, token;
            if (!cfg.TryGetValue("port", out port) || port == null) port = 8765;
            if (!cfg.TryGetValue("token", out token) || token == null) return "config.json no tiene token.";

            var body = new Dictionary<string, object>();
            body["paths"] = files;
            using (var web = new System.Net.WebClient())
            {
                web.Encoding = Encoding.UTF8;
                web.Headers[System.Net.HttpRequestHeader.Authorization] = "Bearer " + token;
                web.Headers[System.Net.HttpRequestHeader.ContentType] = "application/json";
                try
                {
                    web.UploadString("http://127.0.0.1:" + Convert.ToInt32(port) + "/outbox/add", json.Serialize(body));
                    return null;
                }
                catch (System.Net.WebException e)
                {
                    var res = e.Response as System.Net.HttpWebResponse;
                    if (res == null) return Unreachable;
                    try
                    {
                        using (var reader = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                        {
                            var answer = json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                            object message;
                            if (answer.TryGetValue("error", out message) && message != null) return message.ToString();
                        }
                    }
                    catch { }
                    return "El PC respondió con un error (" + (int)res.StatusCode + ").";
                }
            }
        }
    }

    public class Card : Grid
    {
        public static bool Still; // preview rendering: final values, no animation
        public event Action Gone;
        public bool Leaving { get; private set; }
        public bool Finished { get; private set; }
        public bool ClosedByUser { get; private set; }

        const double CardWidth = 360;
        const double Chrome = 28;          // padding + border around the content
        const double Inner = CardWidth - Chrome;
        const double MinCardWidth = 280;
        const double MaxPhotoHeight = 400; // a single photo is shown whole, up to this tall
        const double MaxStripHeight = 150;
        const double PlaceholderHeight = 170;
        const double Gap = 6;
        static readonly FontFamily TextFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        static readonly HashSet<string> VideoExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mov", ".mp4", ".m4v", ".avi", ".mkv", ".hevc", ".3gp" };

        // In-memory previews from the server (HEIC, video frames). Never written to disk.
        static readonly Dictionary<string, string> thumbs = new Dictionary<string, string>();
        static ImageSource appIcon;
        static bool appIconLoaded;

        class Cell
        {
            public Border Box;
            public double Aspect = 1;
            public bool Filled;
        }

        readonly Palette p;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly TranslateTransform slide = new TranslateTransform();
        readonly ScaleTransform zoom = new ScaleTransform(1, 1);
        readonly ScaleTransform fold = new ScaleTransform(1, 1);
        readonly BlurEffect blur = new BlurEffect();
        readonly StackPanel content = new StackPanel();
        readonly Grid progress = new Grid();
        readonly ScaleTransform progressFill = new ScaleTransform(0, 1);
        readonly Border close = new Border();
        readonly List<Cell> cells = new List<Cell>();
        readonly List<string> shown = new List<string>();
        readonly TextBlock title, subtitle, when;
        Msg info;
        StackPanel preview;
        int filled, extra, generation;
        bool allPhotos = true, allVideos = true;

        public static void RememberThumb(string path, string data)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(data)) return;
            if (thumbs.Count > 30) thumbs.Clear();
            thumbs[path] = data;
        }

        public Card(Msg m, Palette palette, bool loading)
        {
            info = m;
            p = palette;
            Width = CardWidth;
            HorizontalAlignment = HorizontalAlignment.Left;
            Margin = new Thickness(0, 0, 0, 10);
            Opacity = Still ? 1 : 0;
            Cursor = Cursors.Hand;
            RenderTransformOrigin = new Point(0, 0.5);
            var transforms = new TransformGroup();
            transforms.Children.Add(zoom);
            transforms.Children.Add(slide);
            RenderTransform = transforms;
            LayoutTransform = fold;
            blur.Radius = 0;
            blur.RenderingBias = RenderingBias.Performance;

            var surface = new Border();
            surface.CornerRadius = new CornerRadius(18);
            surface.Background = p.Surface;
            surface.BorderBrush = p.Edge;
            surface.BorderThickness = new Thickness(1);
            surface.Padding = new Thickness(13, 10, 13, 13);
            var shadow = new DropShadowEffect();
            shadow.BlurRadius = 30;
            shadow.ShadowDepth = 8;
            shadow.Direction = 270;
            shadow.Opacity = p.Shadow;
            shadow.Color = Colors.Black;
            surface.Effect = shadow;
            surface.Child = content;
            Children.Add(surface);

            // Header: app icon · "PC Drop · iPhone" · "ahora"
            var header = new DockPanel();
            when = MakeText("ahora", 11, FontWeights.Normal, p.Faint);
            DockPanel.SetDock(when, Dock.Right);
            header.Children.Add(when);
            var left = new StackPanel();
            left.Orientation = Orientation.Horizontal;
            var icon = AppIcon();
            if (icon != null) left.Children.Add(icon);
            var app = MakeText("PC Drop" + (string.IsNullOrEmpty(m.Source) ? "" : " · " + m.Source), 11, FontWeights.SemiBold, p.Faint);
            app.Margin = new Thickness(icon != null ? 6 : 0, 0, 0, 0);
            app.VerticalAlignment = VerticalAlignment.Center;
            left.Children.Add(app);
            header.Children.Add(left);
            content.Children.Add(header);

            // Body: [tile] title / subtitle / progress
            var body = new Grid();
            body.Margin = new Thickness(0, 8, 0, 0);
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bool hasTile = !m.IsVisual;
            if (hasTile)
            {
                var tile = Tile(m.Count > 1 ? "files" : m.Kind, m.Count);
                Grid.SetColumn(tile, 0);
                body.Children.Add(tile);
            }
            var texts = new StackPanel();
            texts.VerticalAlignment = VerticalAlignment.Center;
            texts.Margin = new Thickness(hasTile ? 12 : 0, 0, 0, 0);
            Grid.SetColumn(texts, 1);
            title = MakeText(m.Title, 14.5, FontWeights.SemiBold, p.Primary);
            subtitle = MakeText(m.Subtitle, 12.5, FontWeights.Normal, p.Secondary);
            subtitle.Margin = new Thickness(0, 1, 0, 0);
            texts.Children.Add(title);
            texts.Children.Add(subtitle);
            texts.Children.Add(BuildProgress());
            if (!loading) progress.Visibility = Visibility.Collapsed;
            body.Children.Add(texts);
            content.Children.Add(body);

            if (m.IsVisual) EnsurePreview(m.Count);

            BuildClose();
            Children.Add(close);

            timer.Tick += (s, e) => { timer.Stop(); Dismiss(false); };
            MouseEnter += (s, e) => Hold();
            MouseLeave += (s, e) =>
            {
                To(close, OpacityProperty, 0, 150, null);
                To(when, OpacityProperty, 1, 150, null);
                if (Finished) Wait(TimeSpan.FromSeconds(2));
            };
            MouseLeftButtonUp += (s, e) => { if (!Finished) return; Open(); Dismiss(true); };
            MouseRightButtonUp += (s, e) => { Reveal(); if (Finished) Dismiss(true); };
        }

        // ---------- Building blocks ----------

        static TextBlock MakeText(string text, double size, FontWeight weight, Brush color)
        {
            var t = new TextBlock();
            t.Text = text;
            t.FontFamily = TextFont;
            t.FontSize = size;
            t.FontWeight = weight;
            t.Foreground = color;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            return t;
        }

        static FrameworkElement AppIcon()
        {
            if (!appIconLoaded)
            {
                appIconLoaded = true;
                try
                {
                    string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.png");
                    if (File.Exists(path))
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.DecodePixelWidth = 48;
                        bi.UriSource = new Uri(path);
                        bi.EndInit();
                        bi.Freeze();
                        appIcon = bi;
                    }
                }
                catch { }
            }
            if (appIcon == null) return null;
            var img = new Image();
            img.Source = appIcon;
            img.Width = 16;
            img.Height = 16;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        // Blue tile with a glyph, for anything without a picture.
        FrameworkElement Tile(string kind, int count)
        {
            var host = new Grid();
            host.Width = 44;
            host.Height = 44;
            host.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border();
            tile.CornerRadius = new CornerRadius(11);
            tile.Background = new LinearGradientBrush(Palette.Argb(0xFF2068EE), Palette.Argb(0xFF00C2FF), 45);
            tile.Child = Glyph(Symbol(kind), 19, Brushes.White);
            host.Children.Add(tile);
            if (count > 1)
            {
                var badge = new Border();
                badge.MinWidth = 20;
                badge.Height = 20;
                badge.Padding = new Thickness(5, 0, 5, 0);
                badge.CornerRadius = new CornerRadius(10);
                badge.Background = p.Accent;
                badge.BorderBrush = Brushes.White;
                badge.BorderThickness = new Thickness(1.5);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Bottom;
                badge.Margin = new Thickness(0, 0, -6, -5);
                var n = MakeText(count > 99 ? "99+" : count.ToString(), 10.5, FontWeights.Bold, Brushes.White);
                n.HorizontalAlignment = HorizontalAlignment.Center;
                n.VerticalAlignment = VerticalAlignment.Center;
                badge.Child = n;
                host.Children.Add(badge);
            }
            return host;
        }

        static TextBlock Glyph(string symbol, double size, Brush color)
        {
            var g = new TextBlock();
            g.Text = symbol;
            g.FontFamily = IconFont;
            g.FontSize = size;
            g.Foreground = color;
            g.HorizontalAlignment = HorizontalAlignment.Center;
            g.VerticalAlignment = VerticalAlignment.Center;
            return g;
        }

        static string Symbol(string kind)
        {
            switch (kind)
            {
                case "photo":
                case "photos": return "";
                case "video":
                case "videos": return "";
                case "files": return "";
                case "link": return "";
                case "text": return "";
                case "device": return "";
                default: return "";
            }
        }

        FrameworkElement BuildProgress()
        {
            progress.Height = 4;
            progress.Margin = new Thickness(0, 8, 0, 1);
            var track = new Border();
            track.CornerRadius = new CornerRadius(2);
            track.Background = p.Track;
            var fill = new Border();
            fill.CornerRadius = new CornerRadius(2);
            fill.Background = p.Accent;
            fill.RenderTransformOrigin = new Point(0, 0.5);
            fill.RenderTransform = progressFill;
            progress.Children.Add(track);
            progress.Children.Add(fill);
            return progress;
        }

        void BuildClose()
        {
            close.Width = 22;
            close.Height = 22;
            close.CornerRadius = new CornerRadius(11);
            close.Background = p.CloseFill;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.VerticalAlignment = VerticalAlignment.Top;
            close.Margin = new Thickness(0, 7, 8, 0);
            close.Opacity = 0;
            close.Child = Glyph("", 9, p.Secondary);
            close.MouseLeftButtonUp += (s, e) => { e.Handled = true; ClosedByUser = true; Dismiss(true); };
        }

        // ---------- Picture area ----------

        // One photo shown whole, or a row of up to 3 (each keeps its shape, +N on the last).
        void EnsurePreview(int total)
        {
            if (preview != null) return;
            int n = total <= 1 ? 1 : Math.Min(total, 3);
            extra = total - n;
            preview = new StackPanel();
            preview.Orientation = Orientation.Horizontal;
            preview.HorizontalAlignment = HorizontalAlignment.Center;
            preview.Margin = new Thickness(0, 10, 0, 0);
            for (int i = 0; i < n; i++)
            {
                var cell = new Cell();
                cell.Box = new Border();
                cell.Box.CornerRadius = new CornerRadius(n == 1 ? 12 : 9);
                cell.Box.Background = p.Placeholder;
                cell.Box.Margin = new Thickness(i == 0 ? 0 : Gap, 0, 0, 0);
                preview.Children.Add(cell.Box);
                cells.Add(cell);
                Pulse(cell.Box);
            }
            content.Children.Add(preview);
            Layout(false);
        }

        void Layout(bool animate)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            double cardWidth = CardWidth;
            if (cells.Count == 1)
            {
                var c = cells[0];
                double w = Inner, h = PlaceholderHeight;
                if (c.Filled)
                {
                    h = Inner / c.Aspect;
                    if (h > MaxPhotoHeight)
                    {
                        h = MaxPhotoHeight;
                        w = h * c.Aspect;
                    }
                    cardWidth = Math.Max(MinCardWidth, w + Chrome);
                }
                Resize(c.Box, w, h, animate, ease);
            }
            else if (cells.Count > 1)
            {
                double sum = 0;
                foreach (var c in cells) sum += c.Aspect;
                double h = Math.Min(MaxStripHeight, (Inner - Gap * (cells.Count - 1)) / sum);
                foreach (var c in cells) Resize(c.Box, c.Aspect * h, h, animate, ease);
            }
            if (animate && !Still) To(this, WidthProperty, cardWidth, 340, ease);
            else Width = cardWidth;
        }

        static void Resize(FrameworkElement e, double w, double h, bool animate, IEasingFunction ease)
        {
            if (!animate || Still || double.IsNaN(e.Width))
            {
                e.BeginAnimation(WidthProperty, null);
                e.BeginAnimation(HeightProperty, null);
                e.Width = w;
                e.Height = h;
                return;
            }
            To(e, WidthProperty, w, 340, ease);
            To(e, HeightProperty, h, 340, ease);
        }

        public void AddPhoto(string path)
        {
            if (string.IsNullOrEmpty(path) || shown.Contains(path)) return;
            shown.Add(path);
            EnsurePreview(Math.Max(info.Count, 1));
            if (filled >= cells.Count) return;
            var cell = cells[filled++];
            bool video = VideoExt.Contains(System.IO.Path.GetExtension(path));
            bool single = cells.Count == 1;

            string data;
            BitmapSource img = thumbs.TryGetValue(path, out data) ? FromData(data) : null;
            if (img == null && !video) img = FromFile(path, single ? 720 : 300);

            cell.Box.BeginAnimation(OpacityProperty, null);
            cell.Box.Opacity = 1;
            var overlay = new Grid();
            if (img == null)
            {
                overlay.Children.Add(Glyph(video ? "" : "", 22, p.Faint));
            }
            else
            {
                cell.Aspect = Math.Max(0.3, Math.Min(3.5, img.PixelWidth / (double)img.PixelHeight));
                cell.Filled = true;
                var brush = new ImageBrush(img);
                brush.Stretch = Stretch.UniformToFill;
                cell.Box.Background = brush;
                if (!Still)
                {
                    cell.Box.Opacity = 0;
                    To(cell.Box, OpacityProperty, 1, 320, null);
                }
                if (video) overlay.Children.Add(PlayBadge(single ? 44 : 30));
            }
            if (filled == cells.Count && extra > 0)
            {
                var more = new Border();
                more.CornerRadius = cell.Box.CornerRadius;
                more.Background = Palette.Solid(0x66000000);
                var t = MakeText("+" + extra, 17, FontWeights.SemiBold, Brushes.White);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                more.Child = t;
                overlay.Children.Add(more);
            }
            cell.Box.Child = overlay;
            Layout(true);
        }

        static FrameworkElement PlayBadge(double size)
        {
            var circle = new Border();
            circle.Width = size;
            circle.Height = size;
            circle.CornerRadius = new CornerRadius(size / 2);
            circle.Background = Palette.Solid(0x8C000000);
            circle.BorderBrush = Palette.Solid(0x59FFFFFF);
            circle.BorderThickness = new Thickness(1);
            circle.HorizontalAlignment = HorizontalAlignment.Center;
            circle.VerticalAlignment = VerticalAlignment.Center;
            var g = Glyph("", size * 0.38, Brushes.White);
            g.Margin = new Thickness(size * 0.06, 0, 0, 0);
            circle.Child = g;
            return circle;
        }

        // When fewer pictures arrived than placeholders were shown, rebuild the row to fit.
        void TrimPreview()
        {
            if (preview == null || filled == cells.Count) return;
            var keep = new List<string>(shown);
            content.Children.Remove(preview);
            preview = null;
            cells.Clear();
            shown.Clear();
            filled = 0;
            if (keep.Count == 0)
            {
                Width = CardWidth;
                return;
            }
            int count = info.Count;
            info.Count = keep.Count;
            foreach (string path in keep) AddPhoto(path);
            info.Count = count;
        }

        static BitmapSource FromData(string data)
        {
            if (string.IsNullOrEmpty(data)) return null;
            int comma = data.IndexOf(',');
            if (comma < 0) return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(data.Substring(comma + 1));
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(bytes);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch { return null; }
        }

        // Correctly rotated, downscaled bitmap (iPhone photos carry an EXIF orientation).
        static BitmapSource FromFile(string path, int width)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                int angle = 0;
                try
                {
                    using (var fs = File.OpenRead(path))
                    {
                        var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                        var meta = decoder.Frames[0].Metadata as BitmapMetadata;
                        object o = null;
                        if (meta != null)
                        {
                            try { o = meta.GetQuery("/app1/ifd/{ushort=274}"); } catch { }
                            if (!(o is ushort)) { try { o = meta.GetQuery("System.Photo.Orientation"); } catch { } }
                        }
                        if (o is ushort)
                        {
                            ushort orientation = (ushort)o;
                            angle = orientation == 6 ? 90 : orientation == 3 ? 180 : orientation == 8 ? 270 : 0;
                        }
                    }
                }
                catch { }

                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.DecodePixelWidth = width;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
                if (angle == 0) return image;
                var rotated = new TransformedBitmap(image, new RotateTransform(angle));
                rotated.Freeze();
                return rotated;
            }
            catch { return null; }
        }

        // ---------- Updates from the server ----------

        public void SetProgress(Msg m)
        {
            if (Finished) return;
            info.Count = Math.Max(1, m.Count);
            if (m.Kind != "photo") allPhotos = false;
            if (m.Kind != "video") allVideos = false;
            if (m.Kind == "photo" || m.Kind == "video") EnsurePreview(info.Count);
            double f = Math.Max(0, Math.Min(1, m.Fraction));
            string pct = ((int)Math.Round(f * 100)).ToString() + " %";
            if (m.Title.Length > 0)
            {
                // The server wrote the texts itself (e.g. sending to the iPhone).
                title.Text = m.Title;
                subtitle.Text = m.Subtitle;
            }
            else if (info.Count > 1)
            {
                title.Text = "Recibiendo " + info.Count + (allPhotos ? " fotos…" : allVideos ? " vídeos…" : " archivos…");
                subtitle.Text = (m.Index + 1) + " de " + info.Count + " · " + pct;
            }
            else
            {
                title.Text = m.Kind == "photo" ? "Recibiendo foto…" : m.Kind == "video" ? "Recibiendo vídeo…" : "Recibiendo archivo…";
                subtitle.Text = (string.IsNullOrEmpty(m.Name) ? "" : m.Name + " · ") + pct;
            }
            To(progressFill, ScaleTransform.ScaleXProperty, f, 180, null);
        }

        public void Complete(Msg m)
        {
            Finished = true;
            info = m;
            title.Text = m.Title;
            subtitle.Text = m.Subtitle;
            HideProgress();
            foreach (string path in m.Images) AddPhoto(path);
            TrimPreview();
            if (!IsMouseOver) Wait(m.Hold);
        }

        public void Fail(Msg m)
        {
            Finished = true;
            info = m;
            title.Text = m.Title;
            subtitle.Text = m.Subtitle;
            HideProgress();
            TrimPreview();
            if (!IsMouseOver) Wait(TimeSpan.FromSeconds(3));
        }

        void HideProgress()
        {
            if (progress.Visibility != Visibility.Visible) return;
            if (Still)
            {
                progress.Visibility = Visibility.Collapsed;
                return;
            }
            To(progressFill, ScaleTransform.ScaleXProperty, 1, 160, null);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var shrink = new DoubleAnimation(0, Ms(260));
            shrink.BeginTime = TimeSpan.FromMilliseconds(160);
            shrink.EasingFunction = ease;
            shrink.Completed += (s, e) => progress.Visibility = Visibility.Collapsed;
            progress.BeginAnimation(HeightProperty, shrink);
            var gone = new ThicknessAnimation(new Thickness(0), Ms(260));
            gone.BeginTime = TimeSpan.FromMilliseconds(160);
            gone.EasingFunction = ease;
            progress.BeginAnimation(MarginProperty, gone);
            var fade = new DoubleAnimation(0, Ms(200));
            fade.BeginTime = TimeSpan.FromMilliseconds(160);
            progress.BeginAnimation(OpacityProperty, fade);
        }

        // ---------- Motion ----------

        static Duration Ms(double ms) { return new Duration(TimeSpan.FromMilliseconds(ms)); }

        static void To(DependencyObject target, DependencyProperty prop, double value, double ms, IEasingFunction ease)
        {
            if (Still)
            {
                target.SetValue(prop, value);
                return;
            }
            var a = new DoubleAnimation(value, Ms(ms));
            a.EasingFunction = ease;
            var animatable = target as IAnimatable;
            if (animatable != null) animatable.BeginAnimation(prop, a);
        }

        static void Pulse(UIElement e)
        {
            if (Still) return;
            var a = new DoubleAnimation(1, 0.45, Ms(850));
            a.AutoReverse = true;
            a.RepeatBehavior = RepeatBehavior.Forever;
            a.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
            e.BeginAnimation(OpacityProperty, a);
        }

        public void Enter()
        {
            if (Still) return;
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(220)));
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-30, 0, Ms(480)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1, Ms(480)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1, Ms(480)) { EasingFunction = ease });
        }

        void Wait(TimeSpan delay)
        {
            if (Leaving || !Finished) return;
            timer.Stop();
            timer.Interval = delay;
            timer.Start();
        }

        // Mouse over the card: stop the countdown, and rescue it if it was already fading.
        void Hold()
        {
            timer.Stop();
            To(close, OpacityProperty, 1, 150, null);
            To(when, OpacityProperty, 0, 150, null);
            if (!Leaving) return;
            Leaving = false;
            generation++;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            To(this, OpacityProperty, 1, 220, ease);
            To(blur, BlurEffect.RadiusProperty, 0, 220, ease);
            To(slide, TranslateTransform.YProperty, 0, 220, ease);
            To(zoom, ScaleTransform.ScaleXProperty, 1, 220, ease);
            To(zoom, ScaleTransform.ScaleYProperty, 1, 220, ease);
        }

        // Slowly dissolves: fades out while it blurs, drifts up a touch and shrinks slightly.
        public void Dismiss(bool quick)
        {
            if (Leaving && !quick) return;
            Leaving = true;
            timer.Stop();
            int gen = ++generation;
            double ms = quick ? 260 : 1400;
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            Effect = blur;

            var fade = new DoubleAnimation(0, Ms(ms));
            fade.EasingFunction = ease;
            fade.Completed += (s, e) => { if (gen == generation) Fold(); };
            BeginAnimation(OpacityProperty, fade);
            To(blur, BlurEffect.RadiusProperty, quick ? 8 : 16, ms, new QuadraticEase { EasingMode = EasingMode.EaseIn });
            To(slide, TranslateTransform.YProperty, -8, ms, ease);
            To(zoom, ScaleTransform.ScaleXProperty, 0.97, ms, ease);
            To(zoom, ScaleTransform.ScaleYProperty, 0.97, ms, ease);
        }

        // Collapse the empty space so the cards below glide up instead of jumping.
        void Fold()
        {
            IsHitTestVisible = false;
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var shrink = new DoubleAnimation(0, Ms(240));
            shrink.EasingFunction = ease;
            shrink.Completed += (s, e) => { if (Gone != null) Gone(); };
            fold.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
            BeginAnimation(MarginProperty, new ThicknessAnimation(new Thickness(0), Ms(240)) { EasingFunction = ease });
        }

        public void ShowFaded(double opacity, double blurRadius)
        {
            Opacity = opacity;
            blur.Radius = blurRadius;
            Effect = blur;
        }

        // ---------- Actions ----------

        void Open()
        {
            try
            {
                bool hasFile = !string.IsNullOrEmpty(info.Path) && File.Exists(info.Path);
                if (info.Kind == "link" && !string.IsNullOrEmpty(info.Url)) Process.Start(info.Url);
                else if (hasFile && !string.IsNullOrEmpty(info.Opener)) Process.Start(info.Opener, "\"" + info.Path + "\"");
                else if (hasFile) Process.Start(info.Path);
                else if (!string.IsNullOrEmpty(info.Folder)) Process.Start("explorer.exe", "\"" + info.Folder + "\"");
            }
            catch { Reveal(); }
        }

        void Reveal()
        {
            try
            {
                if (!string.IsNullOrEmpty(info.Path) && File.Exists(info.Path))
                    Process.Start("explorer.exe", "/select,\"" + info.Path + "\"");
                else if (!string.IsNullOrEmpty(info.Folder))
                    Process.Start("explorer.exe", "\"" + info.Folder + "\"");
            }
            catch { }
        }
    }

    public class Overlay : Window
    {
        const int MaxCards = 4;
        readonly StackPanel stack = new StackPanel();
        readonly Dictionary<string, Card> cards = new Dictionary<string, Card>();
        readonly HashSet<string> closedEarly = new HashSet<string>();
        readonly TextWriter output;

        public Overlay(TextWriter output)
        {
            this.output = output;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            var room = new Border();
            room.Padding = new Thickness(20, 16, 28, 34); // space for the shadows
            room.Child = stack;
            Content = room;
            SourceInitialized += (s, e) => Native.MakeQuiet(this);
        }

        public void Handle(Msg m)
        {
            Card card = null;
            if (m.Id.Length > 0) cards.TryGetValue(m.Id, out card);
            switch (m.Op)
            {
                case "progress":
                    if (card == null)
                    {
                        if (closedEarly.Contains(m.Id) || Native.FullScreenInFront()) return;
                        card = Add(m, true);
                    }
                    card.SetProgress(m);
                    break;
                case "file":
                    Card.RememberThumb(m.Path, m.Thumb);
                    if (card != null && (m.Kind == "photo" || m.Kind == "video")) card.AddPhoto(m.Path);
                    break;
                case "fail":
                    closedEarly.Remove(m.Id);
                    if (card != null) card.Fail(m);
                    break;
                default: // "done" / "show"
                    if (card == null)
                    {
                        if (closedEarly.Remove(m.Id)) return; // the user closed it while it was loading
                        if (Native.FullScreenInFront())
                        {
                            if (m.Fb != null) output.WriteLine("SKIP " + m.Fb);
                            return;
                        }
                        card = Add(m, false);
                    }
                    card.Complete(m);
                    break;
            }
        }

        Card Add(Msg m, bool loading)
        {
            var card = new Card(m, Palette.Current(), loading);
            string id = m.Id;
            card.Gone += () =>
            {
                stack.Children.Remove(card);
                Card current;
                if (id.Length > 0 && cards.TryGetValue(id, out current) && current == card) cards.Remove(id);
                if (!card.Finished && id.Length > 0)
                {
                    closedEarly.Add(id);
                    if (card.ClosedByUser) output.WriteLine("CLOSED " + id); // e.g. cancels a send to the iPhone
                }
                if (stack.Children.Count == 0) Hide();
            };
            if (id.Length > 0) cards[id] = card;
            stack.Children.Insert(0, card);

            int alive = 0;
            foreach (UIElement child in stack.Children)
            {
                var c = (Card)child;
                if (c.Leaving) continue;
                if (++alive > MaxCards) c.Dismiss(true);
            }

            Rect area = SystemParameters.WorkArea;
            Left = area.Left - 8;
            Top = area.Top - 4;
            if (!IsVisible) Show();
            card.Enter();
            return card;
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "--theme") Palette.Theme = args[i + 1].ToLowerInvariant();
            }
            if (args.Length >= 2 && args[0] == "--preview") return Preview.Render(args[1]);
            if (args.Length >= 2 && args[0] == "--tray-preview") return Tray.Preview(args[1]);
            if (args.Length >= 1 && args[0] == "--send")
            {
                var files = new string[args.Length - 1];
                Array.Copy(args, 1, files, 0, files.Length);
                return SendMode.Run(files);
            }

            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            output.AutoFlush = true;
            var app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var overlay = new Overlay(output);
            var tray = new Tray(output, true);
            app.Exit += (s, e) => tray.Dispose(); // no ghost icon left next to the clock

            var reader = new Thread(() =>
            {
                var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                string line;
                while ((line = input.ReadLine()) != null)
                {
                    Msg m;
                    try { m = Msg.Parse(line); }
                    catch { continue; }
                    app.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            if (m.Op == "status") tray.Update(m);
                            else overlay.Handle(m);
                        }
                        catch { }
                    }));
                }
                // The server went away: so do we.
                app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown()));
            });
            reader.IsBackground = true;
            reader.Start();
            app.Run();
            return 0;
        }
    }

    // Renders sample cards in the current theme to a PNG, for checking the design.
    static class Preview
    {
        public static int Render(string outPath)
        {
            Card.Still = true;
            string dir = System.IO.Path.GetTempPath();
            string landscape = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-a.png"), 1200, 800, 0xFFFF9F5A, 0xFF7059E0);
            string portrait = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-b.png"), 900, 1200, 0xFF3BC9DB, 0xFF1E3A8A);
            string square = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-c.png"), 1000, 1000, 0xFFFFD166, 0xFFEF476F);
            // A "video" whose frame came from the server in memory, like a real .mov would.
            string video = System.IO.Path.Combine(dir, "pcdrop-sample.mov");
            Card.RememberThumb(video, "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(
                SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-d.png"), 1280, 720, 0xFF7BD389, 0xFF1D4E89))));

            var p = Palette.Current();
            var columns = new StackPanel();
            columns.Orientation = Orientation.Horizontal;
            columns.Children.Add(Column(p, Done(p, "photo", "Foto recibida", "IMG_4823.HEIC", portrait),
                                           Loading(p, "photo", 1, 0, 0.45, "IMG_4824.HEIC")));
            var batch = Loading(p, "photo", 5, 2, 0.52, null);
            batch.AddPhoto(landscape);
            batch.AddPhoto(square);
            columns.Children.Add(Column(p, Done(p, "photo", "Foto recibida", "IMG_4821.HEIC", landscape),
                                           Done(p, "video", "Vídeo recibido", "IMG_4825.MOV", video),
                                           batch));

            var root = new Border();
            root.Background = new LinearGradientBrush(Palette.Argb(0xFF2C3550), Palette.Argb(0xFF141824), 90);
            root.Child = columns;
            root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();
            double scale = 1.25;
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * scale), (int)(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bmp.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(outPath)) png.Save(fs);
            return 0;
        }

        static FrameworkElement Column(Palette p, params Card[] cards)
        {
            var panel = new StackPanel();
            panel.Width = 380;
            panel.Margin = new Thickness(20, 16, 8, 24);
            foreach (var c in cards) panel.Children.Add(c);
            return panel;
        }

        static Card Done(Palette p, string kind, string title, string subtitle, string image)
        {
            var m = new Msg();
            m.Op = "done";
            m.Kind = kind;
            m.Title = title;
            m.Subtitle = subtitle;
            m.Source = "iPhone";
            m.Images.Add(image);
            var card = new Card(m, p, false);
            card.Complete(m);
            return card;
        }

        static Card Loading(Palette p, string kind, int count, int index, double fraction, string name)
        {
            var m = new Msg();
            m.Op = "progress";
            m.Kind = kind;
            m.Source = "iPhone";
            m.Count = count;
            m.Index = index;
            m.Fraction = fraction;
            m.Name = name;
            var card = new Card(m, p, true);
            card.SetProgress(m);
            return card;
        }

        // A soft "sunset" picture so the preview shows real-looking photos.
        static string SamplePhoto(string path, int w, int h, uint sky, uint ground)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Palette.Argb(sky), Palette.Argb(ground), 90), null, new Rect(0, 0, w, h));
                double r = Math.Min(w, h) * 0.11;
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(220, 255, 244, 214)), null, new Point(w * 0.66, h * 0.4), r, r);
                var hill = new StreamGeometry();
                using (var g = hill.Open())
                {
                    g.BeginFigure(new Point(0, h * 0.78), true, true);
                    g.BezierTo(new Point(w * 0.3, h * 0.6), new Point(w * 0.6, h * 0.92), new Point(w, h * 0.7), true, true);
                    g.LineTo(new Point(w, h), true, true);
                    g.LineTo(new Point(0, h), true, true);
                }
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(170, 20, 24, 48)), null, hill);
            }
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(path)) png.Save(fs);
            return path;
        }
    }
}
