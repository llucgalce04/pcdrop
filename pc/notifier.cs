// PC Drop notifier: clean notification cards in the top-left corner that slide in,
// wait, and then slowly fade and blur away. Hovering a card keeps it (and brings back
// one that is already fading). Click opens, right-click shows it in its folder.
//
// server.js keeps one instance running and writes one JSON object per line on stdin:
//   {"id","kind","title","subtitle","source","path","folder","image","url","count"}
// When a full-screen app/game is in front, it answers "SKIP <id>" on stdout instead,
// and the server falls back to a normal Windows notification.
//
// Built with the C# 5 compiler that ships with Windows (build-notifier.ps1). No SDK needed.
// "notifier.exe --preview out.png" renders sample cards to a PNG.
using System;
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

namespace PCDrop
{
    public class Note
    {
        public string Id, Kind, Title, Subtitle, Source, Path, Folder, Image, Url;
        public int Count;

        public static Note FromJson(string json)
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            var n = new Note();
            n.Id = Str(d, "id");
            n.Kind = Str(d, "kind") ?? "file";
            n.Title = Str(d, "title") ?? "";
            n.Subtitle = Str(d, "subtitle") ?? "";
            n.Source = Str(d, "source");
            n.Path = Str(d, "path");
            n.Folder = Str(d, "folder");
            n.Image = Str(d, "image");
            n.Url = Str(d, "url");
            object c;
            n.Count = d.TryGetValue("count", out c) && c is int ? (int)c : 1;
            return n;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        public TimeSpan Hold
        {
            get
            {
                if (Kind == "text" || Kind == "device") return TimeSpan.FromSeconds(4.5);
                return TimeSpan.FromSeconds(Count > 1 ? 6 : 5.5);
            }
        }
    }

    public class Palette
    {
        public Brush Surface, Edge, Primary, Secondary, Faint, CloseFill;
        public double Shadow;

        public static Palette Current()
        {
            var p = new Palette();
            if (SystemUsesLightTheme())
            {
                p.Surface = Gradient(0xF7FFFFFF, 0xF2F5F5F7);
                p.Edge = Solid(0x17000000);
                p.Primary = Solid(0xFF1C1C1E);
                p.Secondary = Solid(0xA63C3C43);
                p.Faint = Solid(0x803C3C43);
                p.CloseFill = Solid(0x14000000);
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
    }

    public class Card : Grid
    {
        public event Action Gone;
        public bool Leaving { get; private set; }

        const double Width0 = 360;
        static readonly FontFamily TextFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        readonly Note note;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly TranslateTransform slide = new TranslateTransform();
        readonly ScaleTransform zoom = new ScaleTransform(1, 1);
        readonly ScaleTransform fold = new ScaleTransform(1, 1);
        readonly BlurEffect blur = new BlurEffect();
        readonly Border close;
        int generation;

        public Card(Note note, Palette p)
        {
            this.note = note;
            Width = Width0;
            Margin = new Thickness(0, 0, 0, 10);
            Opacity = 0;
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
            surface.CornerRadius = new CornerRadius(16);
            surface.Background = p.Surface;
            surface.BorderBrush = p.Edge;
            surface.BorderThickness = new Thickness(1);
            surface.Padding = new Thickness(12, 12, 16, 12);
            var shadow = new DropShadowEffect();
            shadow.BlurRadius = 30;
            shadow.ShadowDepth = 8;
            shadow.Direction = 270;
            shadow.Opacity = p.Shadow;
            shadow.Color = Colors.Black;
            surface.Effect = shadow;
            Children.Add(surface);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            surface.Child = row;

            var art = Artwork(note);
            Grid.SetColumn(art, 0);
            row.Children.Add(art);

            var texts = new StackPanel();
            texts.Margin = new Thickness(12, 0, 0, 0);
            texts.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(texts, 1);
            row.Children.Add(texts);

            string header = "PC Drop" + (string.IsNullOrEmpty(note.Source) ? "" : " · " + note.Source);
            texts.Children.Add(MakeText(header, 11, FontWeights.SemiBold, p.Faint));
            var title = MakeText(note.Title, 14.5, FontWeights.SemiBold, p.Primary);
            title.Margin = new Thickness(0, 1, 0, 0);
            texts.Children.Add(title);
            if (note.Subtitle.Length > 0)
            {
                var sub = MakeText(note.Subtitle, 12.5, FontWeights.Normal, p.Secondary);
                sub.Margin = new Thickness(0, 1, 0, 0);
                texts.Children.Add(sub);
            }

            // Small × that appears on hover
            close = new Border();
            close.Width = 22;
            close.Height = 22;
            close.CornerRadius = new CornerRadius(11);
            close.Background = p.CloseFill;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.VerticalAlignment = VerticalAlignment.Top;
            close.Margin = new Thickness(0, 8, 8, 0);
            close.Opacity = 0;
            var x = new TextBlock();
            x.Text = "";
            x.FontFamily = IconFont;
            x.FontSize = 9;
            x.Foreground = p.Secondary;
            x.HorizontalAlignment = HorizontalAlignment.Center;
            x.VerticalAlignment = VerticalAlignment.Center;
            close.Child = x;
            close.MouseLeftButtonUp += (s, e) => { e.Handled = true; Dismiss(true); };
            Children.Add(close);

            timer.Tick += (s, e) => { timer.Stop(); Dismiss(false); };
            MouseEnter += (s, e) => Hold();
            MouseLeave += (s, e) => { Fade(close, 0, 150); Wait(TimeSpan.FromSeconds(2.5)); };
            MouseLeftButtonUp += (s, e) => { Open(); Dismiss(true); };
            MouseRightButtonUp += (s, e) => { Reveal(); Dismiss(true); };
        }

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

        // Photo thumbnail when there is one, otherwise a blue tile with a glyph.
        FrameworkElement Artwork(Note n)
        {
            var host = new Grid();
            host.Width = 46;
            host.Height = 46;
            host.VerticalAlignment = VerticalAlignment.Center;

            var tile = new Border();
            tile.CornerRadius = new CornerRadius(11);
            ImageSource thumb = Thumbnail(n.Image);
            if (thumb != null)
            {
                var brush = new ImageBrush(thumb);
                brush.Stretch = Stretch.UniformToFill;
                tile.Background = brush;
                tile.BorderBrush = Palette.Solid(0x1A000000);
                tile.BorderThickness = new Thickness(0.5);
            }
            else
            {
                tile.Background = new LinearGradientBrush(Palette.Argb(0xFF2068EE), Palette.Argb(0xFF00C2FF), 45);
                var glyph = new TextBlock();
                glyph.Text = Glyph(n.Kind);
                glyph.FontFamily = IconFont;
                glyph.FontSize = 20;
                glyph.Foreground = Brushes.White;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                glyph.VerticalAlignment = VerticalAlignment.Center;
                tile.Child = glyph;
            }
            host.Children.Add(tile);

            if (n.Count > 1)
            {
                var badge = new Border();
                badge.MinWidth = 20;
                badge.Height = 20;
                badge.Padding = new Thickness(5, 0, 5, 0);
                badge.CornerRadius = new CornerRadius(10);
                badge.Background = Palette.Solid(0xFF0A84FF);
                badge.BorderBrush = Brushes.White;
                badge.BorderThickness = new Thickness(1.5);
                badge.HorizontalAlignment = HorizontalAlignment.Right;
                badge.VerticalAlignment = VerticalAlignment.Bottom;
                badge.Margin = new Thickness(0, 0, -6, -5);
                var count = new TextBlock();
                count.Text = n.Count > 99 ? "99+" : n.Count.ToString();
                count.FontFamily = TextFont;
                count.FontSize = 10.5;
                count.FontWeight = FontWeights.Bold;
                count.Foreground = Brushes.White;
                count.HorizontalAlignment = HorizontalAlignment.Center;
                count.VerticalAlignment = VerticalAlignment.Center;
                badge.Child = count;
                host.Children.Add(badge);
            }
            return host;
        }

        static string Glyph(string kind)
        {
            switch (kind)
            {
                case "photo": return "";
                case "video": return "";
                case "files": return "";
                case "link": return "";
                case "text": return "";
                case "device": return "";
                default: return "";
            }
        }

        // Small, correctly rotated thumbnail (iPhone photos carry an EXIF orientation).
        static ImageSource Thumbnail(string path)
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
                        object o = meta != null ? meta.GetQuery("/app1/ifd/{ushort=274}") : null;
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
                image.DecodePixelWidth = 128;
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

        // ---------- Motion ----------

        static Duration Ms(double ms) { return new Duration(TimeSpan.FromMilliseconds(ms)); }

        static void Animate(Animatable target, DependencyProperty prop, double to, double ms, IEasingFunction ease)
        {
            var a = new DoubleAnimation(to, Ms(ms));
            a.EasingFunction = ease;
            target.BeginAnimation(prop, a);
        }

        static void Fade(UIElement e, double to, double ms)
        {
            e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, Ms(ms)));
        }

        public void Enter()
        {
            var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(240)));
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-30, 0, Ms(520)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1, Ms(520)) { EasingFunction = ease });
            zoom.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1, Ms(520)) { EasingFunction = ease });
            Wait(note.Hold);
        }

        void Wait(TimeSpan delay)
        {
            if (Leaving) return;
            timer.Stop();
            timer.Interval = delay;
            timer.Start();
        }

        // Mouse over the card: stop the countdown, and rescue it if it was already fading.
        void Hold()
        {
            timer.Stop();
            Fade(close, 1, 150);
            if (!Leaving) return;
            Leaving = false;
            generation++;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, Ms(220)) { EasingFunction = ease });
            Animate(blur, BlurEffect.RadiusProperty, 0, 220, ease);
            Animate(slide, TranslateTransform.YProperty, 0, 220, ease);
            Animate(zoom, ScaleTransform.ScaleXProperty, 1, 220, ease);
            Animate(zoom, ScaleTransform.ScaleYProperty, 1, 220, ease);
        }

        // Slowly dissolves: fades out while it blurs, drifts up a touch and shrinks slightly.
        public void Dismiss(bool quick)
        {
            if (Leaving && !quick) return;
            Leaving = true;
            timer.Stop();
            int gen = ++generation;
            double ms = quick ? 280 : 1900;
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            Effect = blur;

            var fade = new DoubleAnimation(0, Ms(ms));
            fade.EasingFunction = ease;
            fade.Completed += (s, e) => { if (gen == generation) Fold(); };
            BeginAnimation(OpacityProperty, fade);
            Animate(blur, BlurEffect.RadiusProperty, quick ? 8 : 16, ms, new QuadraticEase { EasingMode = EasingMode.EaseIn });
            Animate(slide, TranslateTransform.YProperty, -8, ms, ease);
            Animate(zoom, ScaleTransform.ScaleXProperty, 0.97, ms, ease);
            Animate(zoom, ScaleTransform.ScaleYProperty, 0.97, ms, ease);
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

        public void ShowStill(double opacity, double blurRadius)
        {
            Opacity = opacity;
            if (blurRadius > 0) { blur.Radius = blurRadius; Effect = blur; }
        }

        // ---------- Actions ----------

        void Open()
        {
            try
            {
                if (note.Kind == "link" && !string.IsNullOrEmpty(note.Url)) Process.Start(note.Url);
                else if (!string.IsNullOrEmpty(note.Path) && File.Exists(note.Path)) Process.Start(note.Path);
                else if (!string.IsNullOrEmpty(note.Folder)) Process.Start("explorer.exe", "\"" + note.Folder + "\"");
            }
            catch { Reveal(); }
        }

        void Reveal()
        {
            try
            {
                if (!string.IsNullOrEmpty(note.Path) && File.Exists(note.Path))
                    Process.Start("explorer.exe", "/select,\"" + note.Path + "\"");
                else if (!string.IsNullOrEmpty(note.Folder))
                    Process.Start("explorer.exe", "\"" + note.Folder + "\"");
            }
            catch { }
        }
    }

    public class Overlay : Window
    {
        const int MaxCards = 4;
        readonly StackPanel stack = new StackPanel();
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

        public void Push(Note note)
        {
            if (Native.FullScreenInFront())
            {
                output.WriteLine("SKIP " + note.Id);
                return;
            }
            var card = new Card(note, Palette.Current());
            card.Gone += () =>
            {
                stack.Children.Remove(card);
                if (stack.Children.Count == 0) Hide();
            };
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
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--preview") return Preview.Render(args[1]);

            var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            output.AutoFlush = true;
            var app = new Application();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var overlay = new Overlay(output);

            var reader = new Thread(() =>
            {
                var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
                string line;
                while ((line = input.ReadLine()) != null)
                {
                    Note note;
                    try { note = Note.FromJson(line); }
                    catch { continue; }
                    app.Dispatcher.BeginInvoke(new Action(() => overlay.Push(note)));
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

    // Renders sample cards (light and dark, plus one mid-fade) to a PNG, for checking the design.
    static class Preview
    {
        public static int Render(string outPath)
        {
            string icon = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.png");
            var root = new StackPanel();
            root.Orientation = Orientation.Horizontal;
            root.Children.Add(Column(Palette.Current(), icon, Palette.Argb(0xFFDCE3EE), Palette.Argb(0xFFB9C7DD)));
            root.Children.Add(Column(Dark(), icon, Palette.Argb(0xFF2C3550), Palette.Argb(0xFF141824)));
            root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            root.Arrange(new Rect(root.DesiredSize));
            root.UpdateLayout();
            double scale = 1.5;
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * scale), (int)(root.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bmp.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = File.Create(outPath)) png.Save(fs);
            return 0;
        }

        static Palette Dark()
        {
            var p = new Palette();
            p.Surface = new LinearGradientBrush(Palette.Argb(0xF22B2B2F), Palette.Argb(0xF21E1E21), 90);
            p.Edge = Palette.Solid(0x24FFFFFF);
            p.Primary = Palette.Solid(0xFFFFFFFF);
            p.Secondary = Palette.Solid(0xB3EBEBF5);
            p.Faint = Palette.Solid(0x80EBEBF5);
            p.CloseFill = Palette.Solid(0x2EFFFFFF);
            p.Shadow = 0.45;
            return p;
        }

        static FrameworkElement Column(Palette p, string icon, Color top, Color bottom)
        {
            var panel = new StackPanel();
            var box = new Border();
            box.Background = new LinearGradientBrush(top, bottom, 90);
            box.Padding = new Thickness(20, 16, 28, 34);
            box.Child = panel;

            panel.Children.Add(Sample(p, "photo", "Foto recibida", "IMG_4821.jpg", icon, 1, 1, 0));
            panel.Children.Add(Sample(p, "files", "3 fotos recibidas", "IMG_4822.jpg, IMG_4823.jpg y 1 más", icon, 3, 1, 0));
            panel.Children.Add(Sample(p, "link", "Enlace abierto", "youtube.com/watch?v=dQw4w9", null, 1, 1, 0));
            panel.Children.Add(Sample(p, "text", "Texto copiado", "Mañana a las 10 en la entrada principal", null, 1, 0.45, 9));
            return box;
        }

        static Card Sample(Palette p, string kind, string title, string subtitle, string image, int count, double opacity, double blur)
        {
            var n = new Note();
            n.Kind = kind;
            n.Title = title;
            n.Subtitle = subtitle;
            n.Source = "iPhone";
            n.Image = image;
            n.Count = count;
            var card = new Card(n, p);
            card.ShowStill(opacity, blur);
            return card;
        }
    }
}
