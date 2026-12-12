using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LightRouter.Background;
using LightRouter.Configuration;
using LightRouter.Security;
using Microsoft.Extensions.DependencyInjection;

namespace LightRouter.Hosting;

/// <summary>Notification-area icon: open panel, pause/resume API, switch mode/profile, autostart, exit.</summary>
public sealed class TrayController : ApplicationContext
{
    private readonly RouterApplication _router;
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _modeMenu;
    private readonly ToolStripMenuItem _profileMenu;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _autostartItem;
    private readonly SynchronizationContext? _uiContext;
    private readonly RouterState _state;
    private Icon? _currentIcon;
    private IntPtr _iconHandle;
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayController(RouterApplication router)
    {
        _router = router;
        _uiContext = SynchronizationContext.Current;
        _state = router.App.Services.GetRequiredService<RouterState>();
        // Web panel "Выключить" button: exit on the UI thread like the tray Exit menu.
        _state.ShutdownRequested += OnShutdownRequested;

        _menu = new ContextMenuStrip { ShowImageMargin = false };
        _menu.Opening += (_, _) => RefreshMenu();

        _statusItem = new ToolStripMenuItem("LightRouter") { Enabled = false };
        _modeMenu = new ToolStripMenuItem("Режим");
        _profileMenu = new ToolStripMenuItem("Профиль");
        _pauseItem = new ToolStripMenuItem("Пауза API", null, (_, _) => TogglePause());
        _autostartItem = new ToolStripMenuItem("Автозагрузка", null, (_, _) => ToggleAutostart());

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Открыть панель", null, (_, _) => OpenPanel()));
        _menu.Items.Add(_modeMenu);
        _menu.Items.Add(_profileMenu);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(_autostartItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Показать ключи", null, (_, _) => ShowCredentials(false)));
        _menu.Items.Add(new ToolStripMenuItem("Копировать ключ клиента", null, (_, _) => CopyClientKey()));
        _menu.Items.Add(new ToolStripMenuItem("Папка данных", null, (_, _) => OpenDataFolder()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(new ToolStripMenuItem("Выход", null, (_, _) => ExitApplication()));

        _icon = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = _menu,
            Text = "LightRouter"
        };
        _icon.DoubleClick += (_, _) => OpenPanel();

        RefreshMenu();
        UpdateIcon();

        if (router.FirstRun.CreatedConfig && (router.FirstRun.ClientKey is not null || router.FirstRun.AdminPassword is not null))
        {
            var timer = new System.Windows.Forms.Timer { Interval = 900 };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                timer.Dispose();
                ShowCredentials(firstRun: true);
            };
            timer.Start();
        }
        else
        {
            _icon.ShowBalloonTip(2500, "LightRouter", $"Работает на {PanelUrl}", ToolTipIcon.Info);
        }
    }

    private string PanelUrl
    {
        get
        {
            var cfg = _router.Store.Current;
            var port = cfg.Server.Port;
            return $"http://127.0.0.1:{port}/";
        }
    }

    private void RefreshMenu()
    {
        var cfg = _router.Store.Current;
        var profile = cfg.FindProfile(cfg.ActiveProfile);
        var mode = profile?.Mode ?? cfg.Mode;
        var state = _router.App.Services.GetRequiredService<RouterState>();

        _statusItem.Text = $"{(state.Paused ? "Пауза" : "Работает")} · {ModeName(mode)} · {profile?.Name ?? cfg.ActiveProfile}";
        _pauseItem.Checked = state.Paused;
        _pauseItem.Text = state.Paused ? "Продолжить API" : "Пауза API";
        try { _autostartItem.Checked = Autostart.IsEnabled(); } catch { _autostartItem.Checked = false; }

        _modeMenu.DropDownItems.Clear();
        foreach (var m in Modes.All)
        {
            var item = new ToolStripMenuItem(ModeName(m))
            {
                Checked = string.Equals(mode, m, StringComparison.OrdinalIgnoreCase),
                Tag = m
            };
            item.Click += (_, _) => SetMode((string)item.Tag!);
            _modeMenu.DropDownItems.Add(item);
        }

        _profileMenu.DropDownItems.Clear();
        foreach (var p in cfg.Profiles)
        {
            var item = new ToolStripMenuItem(p.Name)
            {
                Checked = string.Equals(p.Id, cfg.ActiveProfile, StringComparison.OrdinalIgnoreCase),
                Tag = p.Id
            };
            item.Click += (_, _) => SetProfile((string)item.Tag!);
            _profileMenu.DropDownItems.Add(item);
        }

        _icon.Text = Truncate($"LightRouter · {ModeName(mode)} · {profile?.Name}", 63);
        UpdateIcon();
    }

    private void SetMode(string mode)
    {
        try
        {
            var clone = _router.Store.Current.Clone();
            clone.Mode = mode;
            var result = _router.Store.Apply(clone);
            if (!result.Ok)
            {
                ShowError("Не удалось переключить режим:\n" + string.Join("\n", result.Errors));
                return;
            }
            _router.Stats.AddEvent("info", "mode", $"Режим переключён на {mode} из трея.");
        }
        catch (Exception ex)
        {
            ShowError("Ошибка: " + ex.Message);
        }
        RefreshMenu();
    }

    private void SetProfile(string profileId)
    {
        try
        {
            var clone = _router.Store.Current.Clone();
            clone.ActiveProfile = profileId;
            var result = _router.Store.Apply(clone);
            if (!result.Ok)
            {
                ShowError("Не удалось активировать профиль:\n" + string.Join("\n", result.Errors));
                return;
            }
            _router.Stats.AddEvent("info", "profile", $"Профиль переключён на '{profileId}' из трея.");
        }
        catch (Exception ex)
        {
            ShowError("Ошибка: " + ex.Message);
        }
        RefreshMenu();
    }

    private void TogglePause()
    {
        var state = _router.App.Services.GetRequiredService<RouterState>();
        state.SetPaused(!state.Paused);
        _router.Stats.AddEvent("info", "server", state.Paused ? "API приостановлен из трея." : "API возобновлён из трея.");
        RefreshMenu();
    }

    private void ToggleAutostart()
    {
        try
        {
            var enable = !Autostart.IsEnabled();
            Autostart.Set(enable);
            _router.Stats.AddEvent("info", "autostart", enable ? "Автозагрузка включена." : "Автозагрузка выключена.");
        }
        catch (Exception ex)
        {
            ShowError("Автозагрузка доступна только для опубликованного LightRouter.exe.\n\n" + ex.Message);
        }
        RefreshMenu();
    }

    private void OpenPanel()
    {
        try
        {
            Process.Start(new ProcessStartInfo(PanelUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError("Не удалось открыть панель: " + ex.Message);
        }
    }

    private void CopyClientKey()
    {
        var key = _router.Store.GetClientKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            ShowError("Ключ клиента недоступен. Сгенерируйте новый в панели (Security → Rotate).");
            return;
        }
        try
        {
            Clipboard.SetText(key);
            _icon.ShowBalloonTip(1500, "LightRouter", "Ключ клиента скопирован в буфер обмена.", ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            ShowError("Буфер обмена недоступен: " + ex.Message);
        }
    }

    private void ShowCredentials(bool firstRun)
    {
        var client = _router.Store.GetClientKey() ?? "(недоступен)";
        var admin = _router.Store.GetAdminPassword() ?? "(недоступен)";
        var text =
            $"Адрес панели: {PanelUrl}\n\n" +
            $"Ключ клиента (для OpenCode):\n{client}\n\n" +
            $"Пароль администратора (для панели):\n{admin}\n\n" +
            (firstRun ? "Оба значения сохранены в защищённом хранилище Windows DPAPI.\n" : "") +
            "Значения скопированы в буфер обмена.";
        try { Clipboard.SetText($"Client key: {client}\nAdmin password: {admin}\nURL: {PanelUrl}"); } catch { }
        MessageBox.Show(text, "LightRouter", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OpenDataFolder()
    {
        try { Process.Start(new ProcessStartInfo(_router.Paths.DataDir) { UseShellExecute = true }); }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnShutdownRequested()
    {
        if (_uiContext is not null)
            _uiContext.Post(_ => ExitApplication(), null);
        else
            ExitApplication();
    }

    private void ExitApplication()
    {
        try { _router.StopAsync().GetAwaiter().GetResult(); }
        catch { }
        _router.Stats.SaveIfDirty();
        _icon.Visible = false;
        ExitThread();
    }

    private static string ModeName(string mode) => mode switch
    {
        Modes.ZeroCost => "ZERO COST",
        Modes.FreeFirst => "FREE FIRST",
        Modes.Balanced => "BALANCED",
        Modes.Manual => "MANUAL",
        _ => mode
    };

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value.Substring(0, max - 1) + "…";

    private void UpdateIcon()
    {
        var state = _router.App.Services.GetRequiredService<RouterState>();
        var color = state.Paused ? Color.FromArgb(240, 170, 60) : Color.FromArgb(74, 222, 128);

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(24, 28, 36));
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var pen = new Pen(color, 3.2f);
            g.DrawArc(pen, 6.5f, 6.5f, 19, 19, 40, 280);
            using var dot = new SolidBrush(color);
            g.FillEllipse(dot, 13, 13, 6, 6);
        }

        var handle = bmp.GetHicon();
        var newIcon = Icon.FromHandle(handle);
        var oldHandle = _iconHandle;
        _icon.Icon = newIcon;
        _iconHandle = handle;
        _currentIcon = newIcon;
        if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
    }

    private static void ShowError(string message) =>
        MessageBox.Show(message, "LightRouter", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _state.ShutdownRequested -= OnShutdownRequested;
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            if (_iconHandle != IntPtr.Zero) DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
            _currentIcon = null;
        }
        base.Dispose(disposing);
    }
}
