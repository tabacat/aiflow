using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Aiflow.Core;

namespace Aiflow.Service;

/// <summary>
/// The aiflow icon in the Windows notification area and the Start menu shortcut. Windows PowerShell draws and holds the
/// icon: the service starts its script next to itself, the script asks the panel every few seconds how many tasks wait
/// for a human, and exits with the service.
/// </summary>
public static class Tray
{
    /// <summary>The PowerShell script of the icon.</summary>
    public const string TrayPs = """
param([string]$Url, [int]$ServicePid, [string]$HomeDir, [string]$Browser, [string]$Exe)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# один значок на пользователя: новый ждёт, пока значок прежней службы уйдёт вместе с ней
$mutex = New-Object System.Threading.Mutex($false, 'Local\takt-tray')
try { if (-not $mutex.WaitOne(20000)) { exit } } catch [System.Threading.AbandonedMutexException] { }

# the look of a Windows 11 menu. $false: the menu keeps the default look (a policy of the machine can forbid to compile)
function Start-MenuLook {
  try {
    Add-Type -ErrorAction Stop -ReferencedAssemblies 'System.Windows.Forms', 'System.Drawing' -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Aiflow
{
    // Windows PowerShell 5.1 compiles it: C# 5 only
    public sealed class MenuLook : ToolStripRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativePoint { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        struct IconId { public int Size; public IntPtr Window; public int Id; public Guid Item; }

        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref IconId icon, out NativeRect place);
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(NativePoint point, int flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll")] static extern int GetSystemMetricsForDpi(int index, uint dpi);
        [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr handle);

        const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

        readonly float scale;
        readonly bool rounded;
        readonly Color back, text, muted, hover, line, border;

        MenuLook(bool dark, float scale, bool rounded)
        {
            this.scale = scale;
            this.rounded = rounded;
            back = dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249);
            text = dark ? Color.White : Color.FromArgb(27, 27, 27);
            muted = dark ? Color.FromArgb(176, 176, 176) : Color.FromArgb(96, 96, 96);
            hover = dark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(238, 238, 238);
            line = dark ? Color.FromArgb(66, 66, 66) : Color.FromArgb(226, 226, 226);
            border = dark ? Color.FromArgb(70, 70, 70) : Color.FromArgb(208, 208, 208);
        }

        // before the first window of the process: without it Windows stretches the menu and the text is not sharp
        public static void BeSharp()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; // per monitor, version 2
            }
            catch (EntryPointNotFoundException) { }
            SetProcessDPIAware();
        }

        // the theme of the taskbar, where the icon is
        public static bool IsDark()
        {
            object light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1);
            return light is int && (int)light == 0;
        }

        static float ScaleAt(Point point)
        {
            try
            {
                uint x, y;
                NativePoint at = new NativePoint { X = point.X, Y = point.Y };
                if (GetDpiForMonitor(MonitorFromPoint(at, 2), 0, out x, out y) == 0) return x / 96f;
            }
            catch (DllNotFoundException) { }
            return 1f;
        }

        // where the icon is on the screen; empty: Windows does not say. The window and the number of the icon are
        // private fields of NotifyIcon
        public static Rectangle IconBox(NotifyIcon icon)
        {
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            IconId id = new IconId();
            id.Size = Marshal.SizeOf(typeof(IconId));
            id.Window = ((NativeWindow)typeof(NotifyIcon).GetField("window", Hidden).GetValue(icon)).Handle;
            id.Id = Convert.ToInt32(typeof(NotifyIcon).GetField("id", Hidden).GetValue(icon));
            NativeRect r;
            return Shell_NotifyIconGetRect(ref id, out r) == 0 ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
        }

        // native small-icon size for the monitor that hosts the tray icon (SM_CXSMICON = 49)
        public static int IconSize(NotifyIcon icon)
        {
            int size = 0;
            try
            {
                IntPtr monitor = IntPtr.Zero;
                if (icon != null)
                {
                    try
                    {
                        Rectangle box = IconBox(icon);
                        if (!box.IsEmpty)
                        {
                            NativePoint center = new NativePoint { X = box.Left + box.Width / 2, Y = box.Top + box.Height / 2 };
                            monitor = MonitorFromPoint(center, 2); // MONITOR_DEFAULTTONEAREST
                        }
                    }
                    catch { }
                }
                if (monitor == IntPtr.Zero)
                    monitor = MonitorFromPoint(new NativePoint { X = 0, Y = 0 }, 1); // MONITOR_DEFAULTTOPRIMARY
                uint x, y;
                if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out x, out y) == 0 && x > 0)
                {
                    try { size = GetSystemMetricsForDpi(49, x); }
                    catch (EntryPointNotFoundException) { size = (int)Math.Round(16 * (x / 96f)); }
                }
            }
            catch (DllNotFoundException) { }
            if (size <= 0)
            {
                try { size = GetSystemMetrics(49); } catch { }
            }
            if (size <= 0) size = 16;
            return Math.Max(16, Math.Min(64, size));
        }

        // the menu with its items, at each opening: the theme and the monitor can be other ones
        public static void Apply(ContextMenuStrip menu)
        {
            if (SystemInformation.HighContrast) Reset(menu);
            else Apply(menu, IsDark(), ScaleAt(Control.MousePosition));
        }

        public static void Apply(ContextMenuStrip menu, bool dark, float scale)
        {
            int round = 2;
            bool rounded = DwmSetWindowAttribute(menu.Handle, 33, ref round, 4) == 0; // Windows 11
            MenuLook look = new MenuLook(dark, scale, rounded);
            if (rounded)
            {
                int color = ColorTranslator.ToWin32(look.border);
                DwmSetWindowAttribute(menu.Handle, 34, ref color, 4);
            }
            menu.Renderer = look;
            menu.BackColor = look.back;
            menu.ShowImageMargin = false;
            menu.Font = new Font("Segoe UI", look.Px(14), GraphicsUnit.Pixel);
            Font bold = new Font(menu.Font, FontStyle.Bold);
            Font small = new Font("Segoe UI", look.Px(12), GraphicsUnit.Pixel);
            int width = look.Px(200);
            foreach (ToolStripItem item in menu.Items)
            {
                item.Font = !item.Enabled ? small : item.Font.Bold ? bold : menu.Font;
                if (!(item is ToolStripSeparator))
                    width = Math.Max(width, TextRenderer.MeasureText(item.Text, item.Font, Size.Empty, Flags).Width + look.Px(33));
            }
            foreach (ToolStripItem item in menu.Items)
            {
                item.AutoSize = false;
                item.Margin = Padding.Empty;
                item.Size = new Size(width, look.Px(item is ToolStripSeparator ? 9 : item.Enabled ? 32 : 28));
            }
            // the menu sets its own padding: 2 px above and below the items, and a width that does not know the scale
            int space = Math.Max(0, look.Px(4) - 2);
            menu.Items[0].Margin = new Padding(0, space, 0, 0);
            menu.Items[menu.Items.Count - 1].Margin = new Padding(0, 0, 0, space);
            menu.MinimumSize = menu.MaximumSize = new Size(width, 0);
        }

        // the look of the system: high contrast, or a failed Apply
        public static void Reset(ContextMenuStrip menu)
        {
            int byDefault = 0;
            DwmSetWindowAttribute(menu.Handle, 33, ref byDefault, 4);
            menu.RenderMode = ToolStripRenderMode.System;
            menu.BackColor = Color.Empty;
            menu.Font = null;
            menu.MinimumSize = menu.MaximumSize = Size.Empty;
            menu.ShowImageMargin = true;
        }

        int Px(int size) { return (int)Math.Round(size * scale); }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(back);
        }

        // Windows 11 draws the border of a rounded window
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            if (rounded) return;
            using (Pen pen = new Pen(border)) e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            Rectangle box = new Rectangle(Px(4), Px(1), e.Item.Width - Px(8), e.Item.Height - Px(2));
            int d = Px(8);
            using (GraphicsPath path = new GraphicsPath())
            using (SolidBrush brush = new SolidBrush(hover))
            {
                path.AddArc(box.X, box.Y, d, d, 180, 90);
                path.AddArc(box.Right - d, box.Y, d, d, 270, 90);
                path.AddArc(box.Right - d, box.Bottom - d, d, d, 0, 90);
                path.AddArc(box.X, box.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillPath(brush, path);
                e.Graphics.SmoothingMode = SmoothingMode.Default;
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            Rectangle box = new Rectangle(Px(16), 0, e.Item.Width - Px(16), e.Item.Height);
            TextRenderer.DrawText(e.Graphics, e.Item.Text, e.Item.Font, box, e.Item.Enabled ? text : muted, Flags);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int height = Math.Max(1, Px(1));
            using (SolidBrush brush = new SolidBrush(line)) e.Graphics.FillRectangle(brush, 0, (e.Item.Height - height) / 2, e.Item.Width, height);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = text;
            base.OnRenderArrow(e);
        }
    }
}
'@
    [Aiflow.MenuLook]::BeSharp()
    return $true
  } catch { return $false }
}

function Get-IsDark {
  if ($script:look) {
    try { return [Aiflow.MenuLook]::IsDark() } catch { }
  }
  try {
    $v = (Get-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize' -Name 'SystemUsesLightTheme' -ErrorAction Stop).SystemUsesLightTheme
    return ([int]$v -eq 0)
  } catch { return $true }
}

function Get-IconSize {
  if ($script:look) {
    try { return [Aiflow.MenuLook]::IconSize($script:ni) } catch { }
  }
  try {
    $w = [System.Windows.Forms.SystemInformation]::SmallIconSize.Width
    if ($w -gt 0) { return [Math]::Max(16, [Math]::Min(64, $w)) }
  } catch { }
  return 32
}

function New-TaktIcon([int]$count, [bool]$dark, [int]$px = 32) {
  $bmp = New-Object System.Drawing.Bitmap $px, $px
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
  $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
  $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
  $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
  $g.Clear([System.Drawing.Color]::Transparent)
  $file = Join-Path $HomeDir ($(if ($dark) { 'tray-dark.png' } else { 'tray-light.png' }))
  if (Test-Path $file) {
    $img = [System.Drawing.Image]::FromFile($file)
    try { $g.DrawImage($img, 0, 0, $px, $px) } finally { $img.Dispose() }
  } else {
    $pad = [Math]::Max(1, [int][Math]::Round($px / 16.0))
    $fallbackBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(217, 119, 6))
    try { $g.FillEllipse($fallbackBrush, $pad, $pad, ($px - 2 * $pad), ($px - 2 * $pad)) } finally { $fallbackBrush.Dispose() }
  }
  if ($count -gt 0) {
    $d = [float][Math]::Round($px * 0.75)
    $x = [float]($px - $d)
    $y = [float]($px - $d)
    $badgeBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(217, 89, 38))
    $text = if ($count -gt 9) { '9+' } else { "$count" }
    $size = if ($text.Length -gt 1) { [float]($d * 0.56) } else { [float]($d * 0.76) }
    $font = New-Object System.Drawing.Font('Segoe UI', $size, [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $fmt = New-Object System.Drawing.StringFormat ([System.Drawing.StringFormat]::GenericTypographic)
    $fmt.Alignment = [System.Drawing.StringAlignment]::Center
    $fmt.LineAlignment = [System.Drawing.StringAlignment]::Center
    $fmt.FormatFlags = [System.Drawing.StringFormatFlags]::NoWrap
    try {
      $g.FillEllipse($badgeBrush, $x, $y, $d, $d)
      $g.DrawString($text, $font, [System.Drawing.Brushes]::White, (New-Object System.Drawing.RectangleF $x, $y, $d, $d), $fmt)
    } finally {
      $fmt.Dispose(); $font.Dispose(); $badgeBrush.Dispose()
    }
  }
  $g.Dispose()
  $hicon = $bmp.GetHicon()
  $bmp.Dispose()
  return [PSCustomObject]@{ Icon = [System.Drawing.Icon]::FromHandle($hicon); Handle = $hicon }
}

$script:iconHandle = [IntPtr]::Zero
function Set-TrayIcon([int]$count, [bool]$dark, [int]$px = 32) {
  $next = New-TaktIcon $count $dark $px
  $oldIcon = $script:ni.Icon
  $oldHandle = $script:iconHandle
  $script:ni.Icon = $next.Icon
  $script:iconHandle = $next.Handle
  if ($oldIcon) { try { $oldIcon.Dispose() } catch { } }
  if ($oldHandle -ne [IntPtr]::Zero -and $script:look) { try { [void][Aiflow.MenuLook]::DestroyIcon($oldHandle) } catch { } }
}

# язык интерфейса: TAKT_LANG / AIFLOW_LANG (служба передаёт своё окружение), иначе "lang" в config.json; по умолчанию английский
function Get-Lang {
  if ($env:TAKT_LANG -in @('en', 'ru')) { return $env:TAKT_LANG }
  if ($env:AIFLOW_LANG -in @('en', 'ru')) { return $env:AIFLOW_LANG }
  try {
    $cfg = Get-Content -Raw -Encoding UTF8 (Join-Path $HomeDir 'config.json') | ConvertFrom-Json
    if ($cfg.lang -eq 'ru') { return 'ru' }
  } catch { }
  return 'en'
}
$script:lang = Get-Lang
function T([string]$ru, [string]$en) { if ($script:lang -eq 'ru') { return $ru } return $en }

# the task of a request in the background: the answer can take seconds, and this thread also opens the menu
function Start-Web([string]$Uri, [string]$Token) {
  if (-not $script:web) {
    Add-Type -AssemblyName System.Net.Http
    $handler = New-Object System.Net.Http.HttpClientHandler
    $handler.UseProxy = $false
    $script:web = New-Object System.Net.Http.HttpClient $handler
    $script:web.Timeout = [TimeSpan]::FromSeconds(15)
  }
  [void]$script:web.DefaultRequestHeaders.Remove('X-Takt-Token')
  if ($Token) { $script:web.DefaultRequestHeaders.Add('X-Takt-Token', $Token) }
  return $script:web.GetStringAsync($Uri)
}

# the service moves the panel to a new port without a restart and writes it into service.json: follow it
function Sync-Url {
  try {
    $info = Get-Content -Raw -Encoding UTF8 (Join-Path $HomeDir 'service.json') | ConvertFrom-Json
    if ([int]$info.pid -eq $ServicePid -and [int]$info.port -gt 0) { $script:Url = "http://127.0.0.1:$([int]$info.port)" }
  } catch { }
}

# never waits: a call starts the request, a later one returns its answer. $null: no answer yet, or a failed request
function Get-Tray {
  if ($script:request) {
    if (-not $script:request.IsCompleted) { return $null }
    $done = $script:request
    $script:request = $null
    try { return ($done.Result | ConvertFrom-Json) } catch { return $null }
  }
  Sync-Url
  try {
    $token = (Get-Content -Raw -Encoding UTF8 (Join-Path $HomeDir 'panel.token')).Trim()
    $script:request = Start-Web "$Url/api/tray" $token
  } catch { }
  return $null
}

function Show-Warning([string]$text) { $script:ni.ShowBalloonTip(5000, 'Takt', $text, [System.Windows.Forms.ToolTipIcon]::Warning) }

# `takt url` opens the chat where the setting session_open says and shows the window: the click lets it take the foreground
function Open-Address([string]$address) {
  try {
    if ($Exe -and (Test-Path $Exe)) { Start-Process -FilePath $Exe -ArgumentList 'desktop', 'url', $address -WindowStyle Hidden -ErrorAction Stop }
    else { Start-Process $address -ErrorAction Stop }
  } catch {
    Show-Warning ((T 'Не получилось: ' 'Failed: ') + $_.Exception.Message)
  }
}

function Open-Panel {
  # окно открывает работающая служба (команда show): оболочку Takt, иначе приложение или окно браузера
  Sync-Url
  if ($Exe -and (Test-Path $Exe)) {
    Start-Process -FilePath $Exe -ArgumentList 'desktop', 'open' -WindowStyle Hidden
    return
  }
  # установленное приложение (PWA): его ярлык в меню «Пуск» создаёт сам браузер; ярлык установщика Takt
  # (папка Programs\Takt, запуск из %LOCALAPPDATA%\takt) — не приложение
  $programs = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
  $installer = Join-Path $programs 'Takt'
  $appRoot = (Join-Path $env:LOCALAPPDATA 'takt') + '\'
  $shell = New-Object -ComObject WScript.Shell
  $app = Get-ChildItem -Path $programs -Recurse -Filter 'Takt.lnk' | Where-Object {
    $lnk = $shell.CreateShortcut($_.FullName)
    $_.DirectoryName -ne $installer -and -not ("$($lnk.TargetPath) $($lnk.Arguments)".ToLowerInvariant().Contains($appRoot.ToLowerInvariant()))
  } | Select-Object -First 1
  if ($app) { Start-Process -FilePath $app.FullName; return }
  if ($Browser -and (Test-Path $Browser)) { Start-Process -FilePath $Browser -ArgumentList "--app=$Url/", '--window-size=1320,900' }
  else { Start-Process "$Url/" }
}

function Stop-Tray {
  try { if ($script:themeHandler) { [Microsoft.Win32.SystemEvents]::remove_UserPreferenceChanged($script:themeHandler) } } catch { }
  try { if ($script:displayHandler) { [Microsoft.Win32.SystemEvents]::remove_DisplaySettingsChanged($script:displayHandler) } } catch { }
  try { $script:timer.Stop(); $script:ni.Visible = $false; $script:ni.Dispose() } catch { }
  if ($script:iconHandle -ne [IntPtr]::Zero -and $script:look) { try { [void][Aiflow.MenuLook]::DestroyIcon($script:iconHandle) } catch { } }
  try { $mutex.ReleaseMutex() } catch { }
  # the process ends for sure: it does not depend on Run returning
  [Environment]::Exit(0)
}

# "No" is the default button: an accidental click or Enter stops nothing
function Confirm-Stop {
  $text = T "Остановить Takt?`n`nОчередь всех проектов остановится, и этот значок исчезнет. Запущенные сессии агентов продолжат работу, прервётся только текущий ход CLI, которые вы добавили сами. Снова запустить: откройте Takt из меню «Пуск»." "Stop Takt?`n`nThe queue of all projects stops and this icon goes away. Running agent sessions keep working, only the current turn of a CLI that you added yourself is interrupted. To start again, open Takt from the Start menu."
  $owner = New-Object System.Windows.Forms.Form
  $owner.TopMost = $true # never shown: it keeps the question above the other windows
  try {
    $answer = [System.Windows.Forms.MessageBox]::Show($owner, $text, 'Takt', [System.Windows.Forms.MessageBoxButtons]::YesNo,
      [System.Windows.Forms.MessageBoxIcon]::Warning, [System.Windows.Forms.MessageBoxDefaultButton]::Button2)
    return $answer -eq [System.Windows.Forms.DialogResult]::Yes
  } finally { $owner.Dispose() }
}

# the icon stays until the service is gone (Update-Tray): without it a stop that failed looks like a stop
function Stop-Aiflow {
  if ($script:down -or $script:asking) { return }
  $script:asking = $true
  try { $yes = Confirm-Stop } finally { $script:asking = $false }
  if (-not $yes) { return }
  try {
    $script:down = Start-Process -FilePath $Exe -ArgumentList 'down' -WindowStyle Hidden -PassThru -ErrorAction Stop
    $script:timer.Interval = 500
  } catch {
    Show-Warning ((T 'Не получилось: ' 'Failed: ') + $_.Exception.Message)
  }
}

function Short([string]$s, [int]$n) { if ($s.Length -gt $n) { return $s.Substring(0, $n - 1) + '…' } return $s }

function Add-Section([string]$title) {
  [void]$script:menu.Items.Add('-')
  $head = $script:menu.Items.Add($title)
  $head.Enabled = $false
}

# a single & would be a mnemonic: the menu hides it and underlines the next letter
function Add-Address([string]$text, [string]$address) {
  $item = $script:menu.Items.Add((Short $text 90).Replace('&', '&&'))
  $item.Tag = $address
  $item.add_Click({ Open-Address $this.Tag })
}

# from the last answer of the panel (Update-Tray): the menu opens without a request
function Build-Menu {
  $menu = $script:menu
  $menu.Items.Clear()
  $script:lang = Get-Lang
  $open = $menu.Items.Add((T 'Открыть панель' 'Open panel'))
  $open.Font = New-Object System.Drawing.Font($open.Font, [System.Drawing.FontStyle]::Bold)
  $open.add_Click({ Open-Panel })
  $state = $script:state
  if ($state -and $state.waiting -and @($state.waiting).Count) {
    Add-Section (T 'Ждут вас' 'Waiting for you')
    foreach ($w in @($state.waiting)) {
      Add-Address "$($w.project) · $($w.id) — $($w.needs)" "takt://open?id=$([uri]::EscapeDataString($w.id))&project=$([uri]::EscapeDataString($w.key))"
    }
  }
  if ($state -and $state.projects -and @($state.projects).Count) {
    Add-Section (T 'Чаты координаторов' 'Coordinator chats')
    foreach ($p in @($state.projects)) { Add-Address $p.name "takt://chat?project=$([uri]::EscapeDataString($p.key))" }
  }
  [void]$menu.Items.Add('-')
  $stop = $menu.Items.Add((T 'Остановить Takt' 'Stop Takt'))
  $stop.add_Click({ Stop-Aiflow })
  if ($script:look) {
    try { [Aiflow.MenuLook]::Apply($menu) } catch { [Aiflow.MenuLook]::Reset($menu) }
  }
}

# what the menu must not cover: the icon under the cursor; without its place, a box of about its size around the cursor
function Get-IconBox {
  $cursor = [System.Windows.Forms.Control]::MousePosition
  if ($script:look) {
    try {
      $icon = [Aiflow.MenuLook]::IconBox($script:ni)
      if ($icon.Contains($cursor)) { return $icon }
    } catch { }
  }
  $half = [System.Windows.Forms.SystemInformation]::SmallIconSize.Height
  return New-Object System.Drawing.Rectangle ($cursor.X - $half), ($cursor.Y - $half), (2 * $half), (2 * $half)
}

# above the icon; no room there (a taskbar at the top): below it; no room at all: beside it
function Get-MenuPlace([System.Drawing.Rectangle]$icon, [System.Drawing.Size]$size, [System.Drawing.Rectangle]$area) {
  $gap = 4
  $x = $icon.X + [int](($icon.Width - $size.Width) / 2)
  $y = [Math]::Min($icon.Top, $area.Bottom) - $gap - $size.Height
  if ($y -lt $area.Top) {
    $y = [Math]::Max($icon.Bottom, $area.Top) + $gap
    if ($y + $size.Height -gt $area.Bottom) {
      $y = [Math]::Max($area.Top, $area.Bottom - $size.Height)
      $x = $icon.Left - $gap - $size.Width
      if ($x -lt $area.Left) { $x = $icon.Right + $gap }
    }
  }
  $x = [Math]::Max($area.Left, [Math]::Min($x, $area.Right - $size.Width))
  return New-Object System.Drawing.Point $x, $y
}

function Open-Menu {
  Build-Menu
  $size = $script:menu.GetPreferredSize([System.Drawing.Size]::Empty)
  $script:menu.Size = $size # still the one of the menu before: the place would be corrected for it
  $icon = Get-IconBox
  $script:menu.Show((Get-MenuPlace $icon $size ([System.Windows.Forms.Screen]::FromRectangle($icon).WorkingArea)))
}

# the menu that the icon opens. NotifyIcon puts its menu at the cursor and corrects any other place, so it gets an
# empty one that never shows and opens the real one; before that NotifyIcon takes the foreground, and a click
# elsewhere closes the menu
function New-MenuOpener {
  $opener = New-Object System.Windows.Forms.ContextMenuStrip
  $opener.add_Opening({ $_.Cancel = $true; Open-Menu })
  return , $opener
}

$script:count = -1
$script:dark = $null
$script:iconSize = 0
function Sync-IconTheme([int]$n) {
  $isDark = Get-IsDark
  $px = Get-IconSize
  if ($n -ne $script:count -or $isDark -ne $script:dark -or $px -ne $script:iconSize) {
    $script:count = $n
    $script:dark = $isDark
    $script:iconSize = $px
    Set-TrayIcon $n $isDark $px
  }
}

function Update-Tray {
  $ended = $script:down -and $script:down.HasExited # before the look at the service: `down` ends after it
  if (-not (Get-Process -Id $ServicePid)) { Stop-Tray; return }
  if ($ended) {
    $script:down = $null
    $script:timer.Interval = 5000
    Show-Warning (T 'Не удалось остановить Takt: служба продолжает работать.' 'Could not stop Takt: the service is still running.')
  }
  if ($script:down) { return } # the service is stopping: do not wait for its answer
  Sync-IconTheme $(if ($script:count -ge 0) { $script:count } else { 0 })
  $state = Get-Tray
  if ($script:request) { $script:timer.Interval = 250 } else { $script:timer.Interval = 5000 } # soon again for the answer
  if (-not $state) { return }
  $script:state = $state
  $script:lang = Get-Lang
  $n = @($state.waiting).Count
  Sync-IconTheme $n
  if ($n -gt 0) { $tip = T "Takt: ждут вас — $n" "Takt: waiting for you: $n" }
  elseif ($state.active -gt 0) { $tip = T "Takt: в работе — $($state.active)" "Takt: in progress: $($state.active)" }
  else { $tip = T 'Takt: очередь пуста' 'Takt: queue is empty' }
  if ($state.paused) { $tip += (T ' (пауза)' ' (paused)') }
  $script:ni.Text = $tip
}

$script:look = Start-MenuLook
$script:ni = New-Object System.Windows.Forms.NotifyIcon
Sync-IconTheme 0
$script:ni.Text = 'Takt'
$script:themeHandler = [Microsoft.Win32.UserPreferenceChangedEventHandler]{ Sync-IconTheme $(if ($script:count -ge 0) { $script:count } else { 0 }) }
try { [Microsoft.Win32.SystemEvents]::add_UserPreferenceChanged($script:themeHandler) } catch { }
$script:displayHandler = [System.EventHandler]{ Sync-IconTheme $(if ($script:count -ge 0) { $script:count } else { 0 }) }
try { [Microsoft.Win32.SystemEvents]::add_DisplaySettingsChanged($script:displayHandler) } catch { }
$script:menu = New-Object System.Windows.Forms.ContextMenuStrip
Build-Menu # the first build is the slowest one: not at the first click
$script:ni.ContextMenuStrip = New-MenuOpener
$script:ni.add_MouseClick({ if ($_.Button -eq [System.Windows.Forms.MouseButtons]::Left) { Open-Panel } })
$script:ni.Visible = $true
$script:timer = New-Object System.Windows.Forms.Timer
$script:timer.Interval = 5000
$script:timer.add_Tick({ Update-Tray })
$script:timer.Start()
Update-Tray
[System.Windows.Forms.Application]::Run()
$mutex.ReleaseMutex()

""";

    /// <summary>Windows PowerShell on the path, or null.</summary>
    public static string? PowerShell() => ProcessRunner.Which("powershell.exe") ?? ProcessRunner.Which("powershell");

    /// <summary>The command line that runs the icon script.</summary>
    public static List<string> TrayCommand(string script, string url, int pid, string home, string browser, string exe) =>
    [
        PowerShell() ?? "powershell.exe", "-NoProfile", "-STA", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass",
        "-File", script, "-Url", url.TrimEnd('/'), "-ServicePid", pid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "-HomeDir", home, "-Browser", browser, "-Exe", exe,
    ];

    /// <summary>
    /// Starts the icon next to the service. Windows only; false: nothing to show it with. <paramref name="start"/>
    /// starts the command in a folder (a test gives its own); the default starts it hidden and detached.
    /// </summary>
    public static bool StartTray(string url, int pid, string home, string browser, string exe,
        Func<List<string>, string, bool>? start = null, Func<IEnumerable<string>>? processes = null, Action<int>? kill = null)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(url) || PowerShell() is null) return false;
        var script = Path.Combine(home, "tray.ps1");
        try
        {
            WriteEmbeddedIcon(home, "tray-dark.png", "desktop/tray-dark.png");
            WriteEmbeddedIcon(home, "tray-light.png", "desktop/tray-light.png");
            // BOM: Windows PowerShell 5.1 reads a file without it as ANSI and breaks Cyrillic
            File.WriteAllText(script, TrayPs, new UTF8Encoding(true));
            // a test that gives only its own start never touches the real processes
            if (start is null || processes is not null)
            {
                foreach (var stale in StaleTrays((processes ?? ListPowerShells)(), script, pid)) (kill ?? KillPowerShell)(stale);
            }

            return (start ?? StartDetached)(TrayCommand(script, url, pid, home, browser, exe), home);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// The icon scripts of a service that is gone: they hold the mutex of the icon, so the icon of the new service
    /// would never appear. <paramref name="lines"/> are <c>pid|command line</c> of the PowerShell processes; a stale
    /// one runs <paramref name="script"/> with a <c>-ServicePid</c> other than <paramref name="servicePid"/>.
    /// </summary>
    public static List<int> StaleTrays(IEnumerable<string> lines, string script, int servicePid)
    {
        var stale = new List<int>();
        foreach (var line in lines)
        {
            var bar = line.IndexOf('|', StringComparison.Ordinal);
            if (bar < 1 || !int.TryParse(line[..bar], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)) continue;
            var command = line[(bar + 1)..];
            if (pid == Environment.ProcessId || !command.Contains(script, StringComparison.OrdinalIgnoreCase)) continue;
            var m = System.Text.RegularExpressions.Regex.Match(command, @"-ServicePid\s+""?(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var owner) && owner != servicePid)
            {
                stale.Add(pid);
            }
        }

        return stale;
    }

    // pid|command line of every Windows PowerShell process; empty when the query fails
    private static IEnumerable<string> ListPowerShells()
    {
        try
        {
            var info = new ProcessStartInfo(PowerShell() ?? "powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var a in new[]
                     {
                         "-NoProfile", "-Command",
                         "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false; "
                         + "Get-CimInstance Win32_Process | Where-Object Name -eq 'powershell.exe' | ForEach-Object { '{0}|{1}' -f $_.ProcessId, $_.CommandLine }",
                     })
            {
                info.ArgumentList.Add(a);
            }

            using var process = Process.Start(info);
            if (process is null) return [];
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill();
                return [];
            }

            return output.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException)
        {
            return [];
        }
    }

    private static void KillPowerShell(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.ProcessName.Equals("powershell", StringComparison.OrdinalIgnoreCase))
            {
                process.Kill();
                process.WaitForExit(3000);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // gone already, or not ours to stop
        }
    }

    /// <summary>
    /// What starts the icon of the panel at a port for the service (<see cref="ServiceSeams.StartTray"/>). False: not
    /// Windows, no panel (port 0), or <c>"tray": false</c> in the global config. The menu item "Stop aiflow" runs
    /// <paramref name="executable"/> (the binary of this service) with <c>down</c>, hidden.
    /// </summary>
    public static Func<int, bool> Starter(string? executable, Func<List<string>, string, bool>? start = null) => port =>
    {
        if (!OperatingSystem.IsWindows() || port <= 0) return false;
        if (ServiceClient.GlobalConfig().TryGetPropertyValue("tray", out var tray) && tray is System.Text.Json.Nodes.JsonValue v
            && v.TryGetValue<bool>(out var on) && !on)
        {
            return false;
        }

        return StartTray($"http://127.0.0.1:{port}", Environment.ProcessId, ServiceClient.Home(),
            ServiceState.Browser()?[0] ?? "", executable ?? "", start);
    };

    private static bool StartDetached(List<string> command, string cwd)
    {
        var info = new ProcessStartInfo(command[0])
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in command.Skip(1)) info.ArgumentList.Add(a);
        // not disposed: the async readers keep draining the pipes until the tray exits
        var process = Process.Start(info);
        if (process is null) return false;
        process.StandardInput.Close();
        // nobody reads the pipes: drain them so the icon never blocks on a full buffer
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return true;
    }

    /// <summary>The Start menu programs folder of the user.</summary>
    public static string Programs()
    {
        var appData = Environment.GetEnvironmentVariable("APPDATA");
        var baseDir = string.IsNullOrEmpty(appData)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming")
            : appData;
        return Path.Combine(baseDir, "Microsoft", "Windows", "Start Menu", "Programs");
    }

    /// <summary>
    /// Removes the shortcut that aiflow before 0.2.91 put into the Start menu itself (its sign is the icon
    /// <c>aiflow.ico</c> in the aiflow home). The browser makes the shortcut now, with the same name, when the app is
    /// installed. The shortcut of the installer (<c>Programs\aiflow\aiflow.lnk</c>) stays.
    /// </summary>
    public static bool DropOldShortcut(string home, string? programs = null)
    {
        var ico = Path.Combine(home, "aiflow.ico");
        if (!File.Exists(ico)) return false;
        File.Delete(Path.Combine(programs ?? Programs(), "aiflow.lnk"));
        File.Delete(ico);
        return true;
    }

    /// <summary>The root of the app installed by <c>Setup.exe</c>: <c>%LocalAppData%\takt</c>.</summary>
    public static string InstallRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "takt");

    /// <summary>
    /// The shortcut of the installed Takt app (a PWA) in the Start menu; null: not installed.
    /// The shortcut of the installer is not the app: the one in <c>Programs\Takt\</c> and any that runs something
    /// under <paramref name="installRoot"/> (default <see cref="InstallRoot"/>). Windows only (<paramref name="windows"/>).
    /// </summary>
    public static string? InstalledApp(string home, string? programs = null, string? installRoot = null, bool? windows = null)
    {
        if (!(windows ?? OperatingSystem.IsWindows()) || File.Exists(Path.Combine(home, "aiflow.ico"))) return null;
        programs ??= Programs();
        var installerFolder = Path.Combine(programs, "Takt");
        var root = Path.TrimEndingDirectorySeparator(installRoot ?? InstallRoot()) + Path.DirectorySeparatorChar;
        try
        {
            return Directory.EnumerateFiles(programs, "Takt.lnk", SearchOption.AllDirectories)
                .Where(f => !Desktop.UserPath.Same(Path.GetDirectoryName(f)!, installerFolder) && !Names(f, root))
                .OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteEmbeddedIcon(string home, string fileName, string resourceName)
    {
        using var stream = typeof(Tray).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null) return;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var expected = ms.ToArray();
        var path = Path.Combine(home, fileName);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected)) return;
        Directory.CreateDirectory(home);
        File.WriteAllBytes(path, expected);
    }

    // the shortcut names the folder (its target or arguments): the text of a .lnk is ANSI and UTF-16
    private static bool Names(string lnk, string folder)
    {
        try
        {
            var bytes = File.ReadAllBytes(lnk);
            return Encoding.Latin1.GetString(bytes).Contains(folder, StringComparison.OrdinalIgnoreCase)
                || Encoding.Unicode.GetString(bytes).Contains(folder, StringComparison.OrdinalIgnoreCase)
                || (bytes.Length > 1 && Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1).Contains(folder, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
