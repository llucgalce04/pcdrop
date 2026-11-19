// PC Drop notifier: clean notification cards in the top-left corner.
// A card appears as soon as a transfer starts (progress bar, pulsing photo placeholders),
// photos pop in as they arrive (large preview like an iPhone notification, or a strip of
// thumbnails for several), then the card waits a moment and slowly fades and blurs away.
// Hover keeps a card (and rescues one that is fading). Click opens, right-click reveals.
//
// server.js keeps one instance running and writes one JSON object per line on stdin:
//   {"op":"progress","id","kind","name","index","count","fraction","source"}
//   {"op":"file","id","kind","path"}                       a file of the batch finished
//   {"op":"done"|"show","id","fb","kind","title","subtitle","source","path","folder","url","images","count"}
//   {"op":"fail","id","title","subtitle"}
// When a full-screen app/game is in front it answers "SKIP <fb>" on stdout instead of
// drawing, and the server falls back to a normal Windows notification.
//
// Built with the C# 5 compiler that ships with Windows (build-notifier.ps1). No SDK needed.
// "notifier.exe --preview out.png" renders sample cards to a PNG.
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

namespace PCDrop
{
    public class Msg
    {
        public string Op = "show", Id = "", Fb, Kind = "file", Title = "", Subtitle = "", Source, Path, Folder, Url, Name;
        public List<string> Images = new List<string>();
        public int Count = 1, Index;
        public double Fraction;

        public static Msg Parse(string json)
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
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
            object v;
            if (d.TryGetValue("count", out v) && v != null) m.Count = Math.Max(1, Convert.ToInt32(v));
            if (d.TryGetValue("index", out v) && v != null) m.Index = Convert.ToInt32(v);
            if (d.TryGetValue("fraction", out v) && v != null) m.Fraction = Convert.ToDouble(v);
            if (d.TryGetValue("images", out v) && v is IEnumerable && !(v is string))
            {
                foreach (object o in (IEnumerable)v)
                {
                    if (o != null) m.Images.Add(o.ToString());
                }
            }
            return m;
        }

        static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? v.ToString() : null;
        }

        public bool IsPhotoKind
        {
            get { return Kind == "photo" || Kind == "photos"; }
        }

        public TimeSpan Hold
        {
            get
            {
                if (IsPhotoKind) return TimeSpan.FromSeconds(Count > 1 ? 3.8 : 3.4);
                return TimeSpan.FromSeconds(2.8);
            }
        }
    }

    public class Palette
    {
        public Brush Surface, Edge, Primary, Secondary, Faint, CloseFill, Track, Placeholder, Accent;
        public double Shadow;

        public static Palette Current() { return For(SystemUsesLightTheme()); }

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
    }

    public class Card : Grid
    {
        public static bool Still; // preview rendering: final values, no animation
        public event Action Gone;
        public bool Leaving { get; private set; }
        public bool Finished { get; private set; }

        const double CardWidth = 360;
        const double Inner = 332; // card width minus padding and border
        const double Gap = 6;
        static readonly FontFamily TextFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        static readonly FontFamily IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        static ImageSource appIcon;
        static bool appIconLoaded;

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
        readonly List<Border> cells = new List<Border>();
        readonly List<string> photos = new List<string>();
        readonly TextBlock title, subtitle, when;
        Msg info;
        Grid preview;
        int filled, extra, generation;
        bool allPhotos = true, allVideos = true;

        public Card(Msg m, Palette palette, bool loading)
        {
            info = m;
            p = palette;
            Width = CardWidth;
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
            surface.Padding = new Thickness(12, 10, 14, 12);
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
            bool hasTile = !m.IsPhotoKind;
            if (hasTile)
            {
                var tile = Tile(m.Count > 1 && m.Kind != "videos" ? "files" : m.Kind, m.Count);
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

            if (m.IsPhotoKind) EnsurePreview(m.Count);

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
            MouseRightButtonUp += (s, e) => { Reveal(); Dismiss(true); };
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

        // Blue tile with a glyph, for anything that isn't a photo.
        FrameworkElement Tile(string kind, int count)
        {
            var host = new Grid();
            host.Width = 44;
            host.Height = 44;
            host.VerticalAlignment = VerticalAlignment.Center;
            var tile = new Border();
            tile.CornerRadius = new CornerRadius(11);
            tile.Background = new LinearGradientBrush(Palette.Argb(0xFF2068EE), Palette.Argb(0xFF00C2FF), 45);
            var glyph = new TextBlock();
            glyph.Text = Glyph(kind);
            glyph.FontFamily = IconFont;
            glyph.FontSize = 19;
            glyph.Foreground = Brushes.White;
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            glyph.VerticalAlignment = VerticalAlignment.Center;
            tile.Child = glyph;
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

        static string Glyph(string kind)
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
            var x = new TextBlock();
            x.Text = "";
            x.FontFamily = IconFont;
            x.FontSize = 9;
            x.Foreground = p.Secondary;
            x.HorizontalAlignment = HorizontalAlignment.Center;
            x.VerticalAlignment = VerticalAlignment.Center;
            close.Child = x;
            close.MouseLeftButtonUp += (s, e) => { e.Handled = true; Dismiss(true); };
        }

        // Photo area: one large preview, or a strip of up to 3 thumbnails (+N on the last one).
        void EnsurePreview(int total)
        {
            if (preview != null) return;
            int n = total <= 1 ? 1 : Math.Min(total, 3);
            extra = total - n;
            preview = new Grid();
            preview.Margin = new Thickness(0, 10, 0, 0);
            double h = n == 1 ? 170 : Math.Min(130, (Inner - Gap * (n - 1)) / n);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Gap) });
                preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var cell = new Border();
                cell.CornerRadius = new CornerRadius(n == 1 ? 12 : 9);
                cell.Background = p.Placeholder;
                cell.Height = h;
                Grid.SetColumn(cell, i * 2);
                preview.Children.Add(cell);
                cells.Add(cell);
                Pulse(cell);
            }
            content.Children.Add(preview);
        }

        public void AddPhoto(string path)
        {
            if (string.IsNullOrEmpty(path) || photos.Contains(path)) return;
            photos.Add(path);
            EnsurePreview(Math.Max(info.Count, 1));
            if (filled >= cells.Count) return;
            var cell = cells[filled++];
            bool single = cells.Count == 1;
            BitmapSource img = Thumbnail(path, single ? 720 : 280);
            cell.BeginAnimation(OpacityProperty, null);
            cell.Opacity = 1;
            if (img == null)
            {
                // e.g. HEIC without the HEVC codec: keep a calm placeholder
                var glyph = new TextBlock();
                glyph.Text = "";
                glyph.FontFamily = IconFont;
                glyph.FontSize = 22;
                glyph.Foreground = p.Faint;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                glyph.VerticalAlignment = VerticalAlignment.Center;
                cell.Child = glyph;
            }
            else
            {
                var brush = new ImageBrush(img);
                brush.Stretch = Stretch.UniformToFill;
                cell.Background = brush;
                if (!Still)
                {
                    cell.Opacity = 0;
                    To(cell, OpacityProperty, 1, 320, null);
                }
                if (single)
                {
                    double target = Math.Max(120, Math.Min(230, Inner * img.PixelHeight / (double)img.PixelWidth));
                    To(cell, HeightProperty, target, 340, new CubicEase { EasingMode = EasingMode.EaseOut });
                }
            }
            if (filled == cells.Count && extra > 0)
            {
                var more = new Border();
                more.CornerRadius = cell.CornerRadius;
                more.Background = Palette.Solid(0x66000000);
                var t = MakeText("+" + extra, 17, FontWeights.SemiBold, Brushes.White);
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                more.Child = t;
                cell.Child = more;
            }
        }

        // When fewer photos arrived than placeholders were shown, rebuild the strip to fit.
        void TrimPreview()
        {
            if (preview == null || filled == cells.Count) return;
            var keep = new List<string>(photos);
            content.Children.Remove(preview);
            preview = null;
            cells.Clear();
            photos.Clear();
            filled = 0;
            if (keep.Count == 0) return;
            int count = info.Count;
            info.Count = keep.Count;
            foreach (string path in keep) AddPhoto(path);
            info.Count = count;
        }

        // Correctly rotated, downscaled bitmap (iPhone photos carry an EXIF orientation).
        static BitmapSource Thumbnail(string path, int width)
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
                            try { o = meta.GetQuery("/app1/ifd/{ushort=274}"); } catch { }          // JPEG
                            if (!(o is ushort)) { try { o = meta.GetQuery("System.Photo.Orientation"); } catch { } } // HEIC & others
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
            if (m.Kind == "photo") EnsurePreview(info.Count);
            double f = Math.Max(0, Math.Min(1, m.Fraction));
            string pct = ((int)Math.Round(f * 100)).ToString() + " %";
            if (info.Count > 1)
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
                if (info.Kind == "link" && !string.IsNullOrEmpty(info.Url)) Process.Start(info.Url);
                else if (!string.IsNullOrEmpty(info.Path) && File.Exists(info.Path)) Process.Start(info.Path);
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
                    if (card != null && m.Kind == "photo") card.AddPhoto(m.Path);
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
                if (!card.Finished && id.Length > 0) closedEarly.Add(id);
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
                    Msg m;
                    try { m = Msg.Parse(line); }
                    catch { continue; }
                    app.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { overlay.Handle(m); }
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

    // Renders sample cards (light and dark) to a PNG, for checking the design.
    static class Preview
    {
        public static int Render(string outPath)
        {
            Card.Still = true;
            string dir = System.IO.Path.GetTempPath();
            string a = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-a.png"), 1200, 800, 0xFFFF9F5A, 0xFF7059E0);
            string b = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-b.png"), 800, 1000, 0xFF3BC9DB, 0xFF1E3A8A);
            string c = SamplePhoto(System.IO.Path.Combine(dir, "pcdrop-sample-c.png"), 1000, 1000, 0xFFFFD166, 0xFFEF476F);

            var root = new StackPanel();
            root.Orientation = Orientation.Horizontal;
            root.Children.Add(Column(Palette.For(true), a, b, c, 0xFFDCE3EE, 0xFFB9C7DD));
            root.Children.Add(Column(Palette.For(false), a, b, c, 0xFF2C3550, 0xFF141824));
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

        static Msg Make(string op, string kind, string title, string subtitle, int count)
        {
            var m = new Msg();
            m.Op = op;
            m.Kind = kind;
            m.Title = title;
            m.Subtitle = subtitle;
            m.Source = "iPhone";
            m.Count = count;
            return m;
        }

        static FrameworkElement Column(Palette p, string a, string b, string c, uint top, uint bottom)
        {
            var panel = new StackPanel();
            var box = new Border();
            box.Background = new LinearGradientBrush(Palette.Argb(top), Palette.Argb(bottom), 90);
            box.Padding = new Thickness(20, 16, 28, 34);
            box.Child = panel;

            var done = Make("done", "photo", "Foto recibida", "IMG_4821.jpg", 1);
            done.Images.Add(a);
            var c1 = new Card(done, p, false);
            c1.Complete(done);
            panel.Children.Add(c1);

            var loading = Make("progress", "photo", "", "", 1);
            loading.Name = "IMG_4822.jpg";
            loading.Fraction = 0.45;
            var c2 = new Card(loading, p, true);
            c2.SetProgress(loading);
            panel.Children.Add(c2);

            var batch = Make("progress", "photo", "", "", 5);
            batch.Index = 2;
            batch.Fraction = 0.52;
            var c3 = new Card(batch, p, true);
            c3.SetProgress(batch);
            c3.AddPhoto(b);
            c3.AddPhoto(c);
            panel.Children.Add(c3);

            var file = Make("done", "file", "Archivo recibido", "Factura noviembre.pdf", 1);
            var c4 = new Card(file, p, false);
            c4.Complete(file);
            c4.ShowFaded(0.5, 7);
            panel.Children.Add(c4);
            return box;
        }

        // A soft "sunset" picture so the preview shows real-looking photos.
        static string SamplePhoto(string path, int w, int h, uint sky, uint ground)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Palette.Argb(sky), Palette.Argb(ground), 90), null, new Rect(0, 0, w, h));
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(220, 255, 244, 214)), null, new Point(w * 0.68, h * 0.42), w * 0.09, w * 0.09);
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
