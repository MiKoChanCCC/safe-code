using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SafeCode.Desktop;

internal sealed class ClaudeLanguageAssist
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly List<Window> badges = [];
    private Dictionary<string,string>? labels;
    private Dictionary<string,string> settings = new(StringComparer.Ordinal);
    private nint foreground;
    private bool reading;
    private int generation;
    private (int Id, long Started, bool Matched)? previousProcess;

    internal ClaudeLanguageAssist() => timer.Tick += (_, _) => Refresh();
    internal void LoadLabels()
    {
        if (labels != null) return;
        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(
                Path.Combine(AppContext.BaseDirectory, "client-language-labels.json")));
            if (entries?.Count > 0) { labels = entries; return; }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        throw new InvalidOperationException("中文标注词库缺失，请重新安装 SafeCode。");
    }

    internal void LoadSettingsCatalog(string directory)
    {
        var path=Path.Combine(directory,ClaudeDesktopLanguage.AssistSettingsCatalog);
        try
        {
            if (File.Exists(path))
                settings=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(path)) ?? new(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        generation++;
    }

    internal void SetEnabled(bool enabled)
    {
        if (timer.IsEnabled == enabled) return;
        generation++;
        if (enabled)
        {
            LoadLabels();
            timer.Start();
            Refresh();
        }
        else
        {
            timer.Stop();
            foreach (var badge in badges) badge.Close();
            badges.Clear();
        }
    }

    private sealed record Label(string Text, Rect Frame,bool CoversOriginal=false);
    private async void Refresh()
    {
        var window = GetForegroundWindow();
        if (window != foreground)
        {
            foreground = window;
            generation++;
            foreach (var badge in badges) badge.Hide();
        }
        if (window == 0 || reading || labels == null) return;
        int token = generation;
        var settingsLabels = settings;
        reading = true;
        try
        {
            GetWindowThreadProcessId(window, out int pid);
            var result = await Task.Run(async () =>
            {
                using var process = Process.GetProcessById(pid);
                if (!string.Equals(process.ProcessName,"Claude",StringComparison.OrdinalIgnoreCase)) return Array.Empty<Label>();
                var started = process.StartTime.ToFileTimeUtc();
                if (previousProcess is not { } old || old.Id != pid || old.Started != started)
                    previousProcess = (pid,started,await WindowsClaudeDesktop.IsLanguageTargetAsync(process));
                if (previousProcess.Value.Matched) return ReadControls(window, labels,settingsLabels);
                return Array.Empty<Label>();
            });
            if (timer.IsEnabled && token == generation && window == GetForegroundWindow()) ShowLabels(window, result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or
            ArgumentException or ElementNotAvailableException or COMException or UnauthorizedAccessException or IOException)
        {
            foreach (var badge in badges) badge.Hide();
        }
        finally { reading = false; }
    }

    private static Label[] ReadControls(nint window, Dictionary<string,string> labels, Dictionary<string,string> settings)
    {
        var roles = new[] {ControlType.Button,ControlType.Hyperlink,ControlType.MenuItem,ControlType.TabItem,
            ControlType.RadioButton,ControlType.CheckBox,ControlType.ComboBox,ControlType.SplitButton};
        var allowedRoles = new OrCondition(roles.Select(role => (System.Windows.Automation.Condition)new PropertyCondition(
            AutomationElement.ControlTypeProperty,role)).ToArray());
        var visible=new PropertyCondition(AutomationElement.IsOffscreenProperty,false);
        var root = AutomationElement.FromHandle(window);
        var settingsPanel = root.FindFirst(TreeScope.Descendants, new AndCondition(visible,
            new PropertyCondition(AutomationElement.NameProperty,"Settings"),
            new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Group),
                new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Window),
                new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Pane))));
        var names = new OrCondition(labels.Keys.Select(name => (System.Windows.Automation.Condition)new PropertyCondition(
            AutomationElement.NameProperty,name)).ToArray());
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using var active = cache.Activate();
        var filter = settingsPanel != null
            ? new AndCondition(visible,new OrCondition(allowedRoles,new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text)))
            : new AndCondition(visible,allowedRoles,names);
        var catalog = settingsPanel != null ? settings : labels;
        return (settingsPanel ?? root).FindAll(TreeScope.Descendants,filter).Cast<AutomationElement>()
            .Select(item => (item.Cached.Name,item.Cached.BoundingRectangle))
            .Where(item => !item.BoundingRectangle.IsEmpty && catalog.ContainsKey(item.Name))
            .OrderBy(item => item.BoundingRectangle.Width*item.BoundingRectangle.Height).Take(100)
            .Select(item => new Label(catalog[item.Name],item.BoundingRectangle,settingsPanel != null)).ToArray();
    }

    private void ShowLabels(nint target, Label[] items)
    {
        if (!GetWindowRect(target,out var window)) { foreach (var p in badges) p.Hide(); return; }
        double scale = Math.Max(96, GetDpiForWindow(target))/96.0;
        var occupied = new List<Rect>();
        foreach (var item in items)
        {
            var r = item.Frame;
            if (r.Width <= 0 || r.Height <= 0 || r.Left < window.Left-2 || r.Right > window.Right+2
                || r.Top < window.Top || r.Bottom > window.Bottom) continue;
            int width = item.CoversOriginal ? (int)Math.Ceiling(r.Width) : (int)Math.Ceiling((12*item.Text.Length+10)*scale);
            int height = item.CoversOriginal ? (int)Math.Ceiling(r.Height) : (int)Math.Ceiling(19*scale);
            int left = item.CoversOriginal ? (int)r.Left : (int)Math.Min(window.Right-width-2, r.Width>135*scale ? r.Right-width-6*scale : r.Right+3*scale);
            int top = item.CoversOriginal ? (int)r.Top : (int)(r.Top+(r.Height-height)/2);
            var rect = new Rect(left,top,width,height);
            if (occupied.Any(other=>other.IntersectsWith(rect))) continue;
            int index = occupied.Count;
            occupied.Add(rect);
            if (badges.Count == index)
            {
                var badge = new Window { WindowStyle=WindowStyle.None, AllowsTransparency=true,
                    Background=Brushes.Transparent, ShowActivated=false, ShowInTaskbar=false, Topmost=true,
                    Focusable=false, IsHitTestVisible=false, ResizeMode=ResizeMode.NoResize, Width=1,Height=1 };
                badge.Content = new Border { Background=SystemColors.InfoBrush, CornerRadius=new CornerRadius(4),
                    Child=new TextBlock { Foreground=SystemColors.InfoTextBrush, FontSize=11,TextAlignment=TextAlignment.Center,
                        VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center } };
                var handle = new WindowInteropHelper(badge).EnsureHandle();
                SetWindowLong(handle,-20,GetWindowLong(handle,-20)|0x20|0x08000000|0x80);
                badges.Add(badge);
            }
            var current = badges[index];
            var border=(Border)current.Content;
            var text=(TextBlock)border.Child;
            border.Background=item.CoversOriginal ? SystemColors.WindowBrush : SystemColors.InfoBrush;
            border.CornerRadius=new CornerRadius(item.CoversOriginal ? 0 : 4);
            text.Text=item.Text;
            text.TextWrapping=item.CoversOriginal ? TextWrapping.Wrap : TextWrapping.NoWrap;
            text.TextAlignment=item.CoversOriginal && r.Width>120*scale ? TextAlignment.Left : TextAlignment.Center;
            SetWindowPos(new WindowInteropHelper(current).Handle,-1,left,top,width,height,0x0010);
            if (!current.IsVisible) current.Show();
        }
        foreach (var extra in badges.Skip(occupied.Count)) extra.Hide();
    }

    [StructLayout(LayoutKind.Sequential)] private struct WindowRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out WindowRect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int GetWindowLong(nint hwnd,int index);
    [DllImport("user32.dll",EntryPoint="SetWindowLongW")] private static extern int SetWindowLong(nint hwnd,int index,int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd,nint after,int x,int y,int width,int height,uint flags);
}
