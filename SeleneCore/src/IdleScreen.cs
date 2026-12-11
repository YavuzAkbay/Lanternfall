using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Selene
{
    // Left alone for a while (the Idle screen setting), Selene dims into standby: the wallpaper behind it (or the theme's
    // backdrop still when no wallpaper is set) fills the screen with the clock and date at the bottom right, and nothing
    // else. Anywhere in Selene (the home, Collection, menus, settings...), never over a running or starting game, a playing
    // clip, or when Playnite isn't in front. Any button wakes it, and that press does nothing else.
    public static class IdleScreen
    {
        private static DateTime lastTouch = DateTime.Now;
        private static DispatcherTimer watch, tick;
        private static Grid layer;
        private static TextBlock clock, date;
        public static bool Showing { get; private set; }

        public static void Install()
        {
            if (watch != null) return;
            watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
            watch.Tick += (s, e) => Check();
            watch.Start();
        }

        // a button went down: not idle (and the idle screen, if up, goes away)
        public static void Touched()
        {
            lastTouch = DateTime.Now;
            if (Showing) Hide();
        }

        public static void Restart() { lastTouch = DateTime.Now; if (Showing) Hide(); }

        private static void Check()
        {
            try
            {
                double minutes = Features.Number("idle");
                var dev = Path.Combine(Path.GetTempPath(), "selene-dev-idle");   // developer switch: after 10 s, once
                bool pretend = File.Exists(dev);
                if (pretend) minutes = 10 / 60.0;
                if (Showing || minutes <= 0 || (DateTime.Now - lastTouch).TotalMinutes < minutes) return;
                if (HomeNav.Launching || HomeNav.GameRunning() || HomeNav.ClipIsPlaying || ProgressToast.Busy) return;
                if (ForkBrand.MediaActive()) { lastTouch = DateTime.Now; return; }   // Lanternfall: the Browser / YouTube is open
                var main = Application.Current.MainWindow;
                if (main == null || !main.IsActive || main.WindowState == WindowState.Minimized) return;
                var host = HomeNav.FindByName(main, "PART_MainHost") as Grid;
                if (host == null) return;
                if (pretend) try { File.Delete(dev); } catch { }
                Show(host);
            }
            catch (Exception ex) { HomeNav.Log("idle: " + ex.Message); }
        }

        // the picture to rest on: the wallpaper behind Selene now, or the theme's backdrop still when none is set
        private static string Backdrop()
        {
            var w = Wallpapers.Current;
            if (!string.IsNullOrEmpty(w)) return w;
            var p = Profiles.Active;
            var theme = p != null && !string.IsNullOrEmpty(p.Theme) ? p.Theme : ThemePalettes.DefaultId;
            return DefaultBackdrop.FileForTheme(theme);
        }

        private static void Show(Grid host)
        {
            Showing = true;
            HomeNav.Log("idle: screen up");
            layer = new Grid { Background = Brushes.Black, Opacity = 0, IsHitTestVisible = false };
            Grid.SetRowSpan(layer, 99);
            Grid.SetColumnSpan(layer, 99);
            Panel.SetZIndex(layer, 9000);
            var file = Backdrop();
            var pic = string.IsNullOrEmpty(file) ? null : Wallpapers.Load(file, 1920);
            if (pic != null)
            {
                var image = new Image { Source = pic, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.LowQuality);
                image.CacheMode = new BitmapCache(1.0);
                layer.Children.Add(image);
            }
            // a dim over it all, deeper along the bottom where the clock sits (everything is added in paint order)
            var dim = new Border { Background = new SolidColorBrush(Color.FromArgb(0x5C, 0, 0, 0)) };
            layer.Children.Add(dim);
            var bottomShade = new Border { VerticalAlignment = VerticalAlignment.Bottom, Height = 420, Background = new LinearGradientBrush(new GradientStopCollection { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Color.FromArgb(0xB8, 0, 0, 0), 1) }, 90) };
            layer.Children.Add(bottomShade);
            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 80, 64) };
            clock = new TextBlock { FontSize = 64, FontFamily = Ui.Display, FontWeight = FontWeights.Light, Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Right };
            date = new TextBlock { FontSize = 20, FontFamily = Ui.Body, Foreground = new SolidColorBrush(Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF)), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 2, 2, 0) };
            right.Children.Add(clock); right.Children.Add(date);
            layer.Children.Add(right);
            host.Children.Add(layer);
            Tick();
            layer.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(1600)) { EasingFunction = Ui.Out() });
            tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            tick.Tick += (s, e) => Tick();
            tick.Start();
        }

        private static void Tick()
        {
            if (clock == null) return;
            clock.Text = DateTime.Now.ToString("h:mm tt");
            date.Text = GameFacts.Date(DateTime.Now, "dddd, MMMM d");
        }

        private static void Hide()
        {
            Showing = false;
            if (tick != null) { tick.Stop(); tick = null; }
            var l = layer;
            layer = null;
            clock = null; date = null;
            if (l == null) return;
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(400)) { EasingFunction = Ui.Out() };
            fade.Completed += (s, e) => { var p = l.Parent as Panel; if (p != null) p.Children.Remove(l); };
            l.BeginAnimation(UIElement.OpacityProperty, fade);
            HomeNav.Log("idle: woke");
        }
    }
}
