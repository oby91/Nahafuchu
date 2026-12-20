using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using System.Windows.Automation;
using System.Windows.Forms;

namespace Nahafuchu;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(true, "Local\\Nahafuchu", out var createdNew);
        if (!createdNew)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new LayoutFixContext(AppSettings.Load()));
    }
}

internal enum DisplayLanguage
{
    English,
    Hebrew
}

internal enum UpdateFrequency
{
    Daily,
    Weekly,
    Monthly,
    EveryStartup
}

internal sealed class AppSettings
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Nahafuchu",
        "settings.json");

    public DisplayLanguage Language { get; set; } = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "he"
        ? DisplayLanguage.Hebrew
        : DisplayLanguage.English;
    public bool IsEnabled { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool CheckForUpdates { get; set; }
    public UpdateFrequency UpdateFrequency { get; set; } = UpdateFrequency.Weekly;
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public bool IsHebrew => Language == DisplayLanguage.Hebrew;

    public static AppSettings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
            if (settings is not null)
            {
                if (!Enum.IsDefined(settings.Language))
                    settings.Language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "he"
                        ? DisplayLanguage.Hebrew
                        : DisplayLanguage.English;
                if (!Enum.IsDefined(settings.UpdateFrequency))
                    settings.UpdateFrequency = UpdateFrequency.Weekly;
                return settings;
            }
        }
        catch
        {
        }

        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }

    public AppSettings Clone() => new()
    {
        Language = Language,
        IsEnabled = IsEnabled,
        StartWithWindows = StartWithWindows,
        CheckForUpdates = CheckForUpdates,
        UpdateFrequency = UpdateFrequency,
        LastUpdateCheckUtc = LastUpdateCheckUtc
    };
}

internal sealed class LayoutFixContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly KeyboardHook _keyboardHook;
    private readonly Control _dispatcher;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _enabledItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _aboutItem;
    private readonly ToolStripMenuItem _helpItem;
    private readonly ToolStripMenuItem _exitItem;
    private AppSettings _settings;
    private bool _operationInProgress;
    private bool _updatePromptOpen;

    public LayoutFixContext(AppSettings settings)
    {
        _settings = settings;
        try
        {
            StartupRegistration.SetEnabled(ShouldStartWithWindows(_settings));
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Could not synchronize startup setting: {exception}");
            _settings.StartWithWindows = false;
        }

        _menu = new ContextMenuStrip { ShowImageMargin = false };
        _enabledItem = new ToolStripMenuItem { CheckOnClick = true, Checked = _settings.IsEnabled };
        _enabledItem.Click += (_, _) => ToggleEnabled();
        _settingsItem = new ToolStripMenuItem();
        _settingsItem.Click += (_, _) => ShowSettings();
        _aboutItem = new ToolStripMenuItem();
        _aboutItem.Click += (_, _) => ShowAbout();
        _helpItem = new ToolStripMenuItem();
        _helpItem.Click += (_, _) => OpenHelp();
        _exitItem = new ToolStripMenuItem();
        _exitItem.Click += (_, _) => ExitThread();
        _menu.Items.AddRange([_enabledItem, new ToolStripSeparator(), _settingsItem, _helpItem, _aboutItem, new ToolStripSeparator(), _exitItem]);

        _trayIcon = new NotifyIcon
        {
            Text = string.Empty,
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application,
            ContextMenuStrip = _menu,
            Visible = true
        };
        ApplyLanguage();

        _dispatcher = new Control();
        _dispatcher.CreateControl();
        _keyboardHook = new KeyboardHook(() => _dispatcher.BeginInvoke(OnF10Pressed), () => _settings.IsEnabled);
        Diagnostics.Write("Nahafuchu started and keyboard hook installed.");
        Application.Idle += StartInitialUpdateCheck;
    }

    private void StartInitialUpdateCheck(object? sender, EventArgs e)
    {
        Application.Idle -= StartInitialUpdateCheck;
        _ = CheckForUpdatesIfDueAsync();
    }

    private void OnF10Pressed()
    {
        if (!_settings.IsEnabled || _operationInProgress)
            return;

        _operationInProgress = true;
        _ = ConvertFocusedTextAsync();
    }

    private async Task ConvertFocusedTextAsync()
    {
        try
        {
            var focus = await FocusSnapshot.TryCaptureAsync();
            if (focus is null)
            {
                Diagnostics.Write("F10 ignored: Windows did not return a focused element.");
                ShowFailure("No focused editor was found.");
                return;
            }

            if (!focus.IsEditable)
            {
                Diagnostics.Write($"F10 ignored: focused element is not editable ({focus.Description}).");
                ShowFailure("The focused item is not an editable text field.");
                return;
            }

            Diagnostics.Write($"F10 accepted: {focus.Description}; selection={focus.HasSelection}.");

            string? sourceText = null;
            if (focus.HasSelection)
            {
                // Rich text editors can expose a selected mixed-direction range in visual order
                // through UI Automation. Prefer the editor's normal copy representation, which
                // preserves the logical character order used by the clipboard and paste.
                sourceText = await ClipboardExchange.CopyFreshTextAsync(focus, reportTimeout: false);
                if (!string.IsNullOrEmpty(sourceText))
                    Diagnostics.Write("Read existing selection through guarded clipboard copy.");
            }
            else if (focus.RequiresSelectionProbe)
            {
                sourceText = await ClipboardExchange.CopyFreshTextAsync(focus, maxAttempts: 15, reportTimeout: false);
                if (!string.IsNullOrEmpty(sourceText))
                    Diagnostics.Write("Detected an existing selection through guarded clipboard copy.");
            }

            if (!focus.HasSelection && string.IsNullOrEmpty(sourceText))
            {
                if (!focus.IsStillActive())
                    return;

                NativeInput.PressKey(Keys.Home);
                NativeInput.PressChord(Keys.ShiftKey, Keys.End);
                await Task.Delay(40);

                if (!focus.IsStillActive())
                {
                    Diagnostics.Write("Stopped after selecting the line: focus changed.");
                    return;
                }
            }

            if (string.IsNullOrEmpty(sourceText))
            {
                sourceText = focus.TryGetSelectedText();
                if (!string.IsNullOrEmpty(sourceText))
                {
                    Diagnostics.Write("Read selected text directly from the focused editor through UI Automation.");
                }
                else
                {
                    Diagnostics.Write("UI Automation returned no selected text; trying guarded clipboard copy.");
                    sourceText = await ClipboardExchange.CopyFreshTextAsync(focus);
                }
            }

            if (string.IsNullOrEmpty(sourceText))
            {
                Diagnostics.Write("Stopped: Ctrl+C did not produce fresh text from the focused editor.");
                ShowFailure("The focused editor did not provide fresh copied text.");
                return;
            }

            var converted = KeyboardLayoutConverter.Convert(sourceText);
            Diagnostics.Write($"Conversion produced output: sourceLength={sourceText.Length}, outputLength={converted.Length}.");
            if (converted == sourceText)
            {
                Diagnostics.Write("Stopped: the keyboard-layout conversion did not change the text.");
                return;
            }

            if (!focus.IsStillActive())
            {
                Diagnostics.Write("Stopped before paste: focus changed.");
                return;
            }

            await ClipboardExchange.PasteTextAsync(converted, focus);
            Diagnostics.Write("Conversion pasted successfully.");

            var switchToHebrew = KeyboardLayoutConverter.TargetIsHebrew(sourceText);
            await InputLanguageSwitcher.SwitchAsync(focus, switchToHebrew);
        }
        catch (ExternalException)
        {
            ShowFailure("The clipboard is currently busy.");
        }
        catch (ElementNotAvailableException)
        {
            ShowFailure("The focused editor changed during conversion.");
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Unexpected failure: {exception}");
            ShowFailure("Conversion failed. See Nahafuchu.log for details.");
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    private void ShowFailure(string message)
    {
        _trayIcon.BalloonTipTitle = _settings.IsHebrew ? "נהפוכו" : "Nahafuchu";
        _trayIcon.BalloonTipText = LocalizeFailure(message);
        _trayIcon.ShowBalloonTip(1500);
    }

    private string LocalizeFailure(string message)
    {
        if (!_settings.IsHebrew)
            return message;

        return message switch
        {
            "No focused editor was found." => "לא נמצא שדה עריכה פעיל.",
            "The focused item is not an editable text field." => "הפריט הפעיל אינו שדה טקסט לעריכה.",
            "The focused editor did not provide fresh copied text." => "שדה העריכה הפעיל לא סיפק טקסט חדש להעתקה.",
            "The clipboard is currently busy." => "לוח הגזירים תפוס כרגע.",
            "The focused editor changed during conversion." => "שדה העריכה השתנה במהלך ההמרה.",
            "Conversion failed. See Nahafuchu.log for details." => "ההמרה נכשלה. פרטים מופיעים בקובץ Nahafuchu.log.",
            _ => message
        };
    }

    private void ApplyLanguage()
    {
        var hebrew = _settings.IsHebrew;
        _menu.RightToLeft = hebrew ? RightToLeft.Yes : RightToLeft.No;
        _enabledItem.Text = _settings.IsEnabled
            ? (hebrew ? "השבת את נהפוכו" : "Disable Nahafuchu")
            : (hebrew ? "הפעל את נהפוכו" : "Enable Nahafuchu");
        _enabledItem.Checked = _settings.IsEnabled;
        _settingsItem.Text = hebrew ? "הגדרות..." : "Settings...";
        _helpItem.Text = hebrew ? "עזרה" : "Help";
        _aboutItem.Text = hebrew ? "אודות נהפוכו" : "About Nahafuchu";
        _exitItem.Text = hebrew ? "יציאה" : "Exit";
        _trayIcon.Text = hebrew
            ? "נהפוכו: F10 ממיר טקסט ומחליף שפה"
            : "Nahafuchu: F10 converts text layout";
    }

    private void ToggleEnabled()
    {
        _settings.IsEnabled = _enabledItem.Checked;
        try
        {
            _settings.Save();
            Diagnostics.Write(_settings.IsEnabled ? "Conversion enabled from tray menu." : "Conversion paused from tray menu.");
            ApplyLanguage();
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Could not save enabled setting: {exception}");
            _settings.IsEnabled = !_enabledItem.Checked;
            ApplyLanguage();
            ShowFailure("Conversion failed. See Nahafuchu.log for details.");
        }
    }

    private void ShowSettings()
    {
        using var dialog = new SettingsDialog(_settings);
        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        var updated = dialog.UpdatedSettings;
        try
        {
            StartupRegistration.SetEnabled(ShouldStartWithWindows(updated));
            updated.Save();
            _settings = updated;
            ApplyLanguage();
            Diagnostics.Write($"Settings saved: language={_settings.Language}, startWithWindows={_settings.StartWithWindows}.");
            if (_settings.CheckForUpdates)
                _ = CheckForUpdatesIfDueAsync(force: true);
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Could not apply settings: {exception}");
            MessageBox.Show(
                dialog,
                _settings.IsHebrew ? "לא ניתן לשמור את ההגדרות. בדוק את הרשאות המשתמש." : "Settings could not be saved. Check your user permissions.",
                _settings.IsHebrew ? "נהפוכו" : "Nahafuchu",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void ShowAbout()
    {
        using var dialog = new AboutDialog(_settings.IsHebrew);
        dialog.ShowDialog();
    }

    private static bool ShouldStartWithWindows(AppSettings settings) =>
        settings.StartWithWindows || (settings.CheckForUpdates && settings.UpdateFrequency == UpdateFrequency.EveryStartup);

    private void OpenHelp()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/oby91/Nahafuchu") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Could not open GitHub help page: {exception}");
            ShowFailure("Conversion failed. See Nahafuchu.log for details.");
        }
    }

    private async Task CheckForUpdatesIfDueAsync(bool force = false)
    {
        if (!_settings.CheckForUpdates || _updatePromptOpen)
            return;

        var now = DateTimeOffset.UtcNow;
        var due = force || _settings.UpdateFrequency == UpdateFrequency.EveryStartup || _settings.LastUpdateCheckUtc is null;
        if (!due && _settings.LastUpdateCheckUtc is { } last)
        {
            due = _settings.UpdateFrequency switch
            {
                UpdateFrequency.Daily => now >= last.AddDays(1),
                UpdateFrequency.Monthly => now >= last.AddMonths(1),
                _ => now >= last.AddDays(7)
            };
        }

        if (!due)
            return;

        try
        {
            var update = await UpdateService.FindUpdateAsync();
            _settings.LastUpdateCheckUtc = now;
            _settings.Save();
            if (update is null || _dispatcher.IsDisposed || !_settings.CheckForUpdates)
                return;

            _updatePromptOpen = true;
            var current = typeof(Program).Assembly.GetName().Version ?? new Version(1, 0);
            var answer = MessageBox.Show(
                _settings.IsHebrew
                    ? $"נמצאה גרסה חדשה ({update.Version}). הגרסה הנוכחית היא {current.ToString(3)}. להוריד ולהתקין עכשיו?"
                    : $"A new version ({update.Version}) is available. You have {current.ToString(3)}. Download and install it now?",
                _settings.IsHebrew ? "עדכון לנהפוכו" : "Nahafuchu Update",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);

            if (answer == DialogResult.Yes)
            {
                _trayIcon.BalloonTipTitle = _settings.IsHebrew ? "נהפוכו" : "Nahafuchu";
                _trayIcon.BalloonTipText = _settings.IsHebrew ? "מוריד את העדכון..." : "Downloading the update...";
                _trayIcon.ShowBalloonTip(2500);
                var installer = await UpdateService.DownloadInstallerAsync(update);
                Process.Start(new ProcessStartInfo(installer)
                {
                    Arguments = "/S /START",
                    UseShellExecute = true
                });
                ExitThread();
            }
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"Update check failed: {exception}");
        }
        finally
        {
            _updatePromptOpen = false;
        }
    }

    protected override void ExitThreadCore()
    {
        _keyboardHook.Dispose();
        _dispatcher.Dispose();
        _menu.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.ExitThreadCore();
    }
}

internal sealed class SettingsDialog : Form
{
    private readonly ComboBox _language = new();
    private readonly Label _shortcutLabel = new();
    private readonly CheckBox _startWithWindows = new();
    private readonly CheckBox _checkForUpdates = new();
    private readonly ComboBox _updateFrequency = new();
    private readonly bool _hebrew;
    private bool _preferredStartWithWindows;
    private bool _startupCheckRequired;
    private bool _updatingStartupControl;

    public AppSettings UpdatedSettings { get; }

    public SettingsDialog(AppSettings current)
    {
        UpdatedSettings = current.Clone();
        _hebrew = current.IsHebrew;
        _preferredStartWithWindows = current.StartWithWindows;
        Text = _hebrew ? "הגדרות נהפוכו" : "Nahafuchu Settings";
        ClientSize = new Size(460, 340);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        RightToLeft = _hebrew ? RightToLeft.Yes : RightToLeft.No;
        RightToLeftLayout = _hebrew;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;

        var languageLabel = new Label
        {
            AutoSize = true,
            Location = new Point(24, 28),
            Text = _hebrew ? "שפת תצוגה:" : "Display language:"
        };
        _language.DropDownStyle = ComboBoxStyle.DropDownList;
        _language.Items.AddRange(["English", "עברית"]);
        _language.SelectedIndex = current.Language == DisplayLanguage.Hebrew ? 1 : 0;
        _language.Location = new Point(24, 55);
        _language.Size = new Size(375, 28);

        _shortcutLabel.AutoSize = true;
        _shortcutLabel.Location = new Point(24, 98);
        _shortcutLabel.Text = _hebrew ? "קיצור מקשים: F10" : "Keyboard shortcut: F10";

        _startWithWindows.AutoSize = true;
        _startWithWindows.Checked = _preferredStartWithWindows;
        _startWithWindows.Location = new Point(24, 128);
        _startWithWindows.Text = _hebrew ? "הפעל את נהפוכו עם הכניסה ל־Windows" : "Start Nahafuchu when I sign in to Windows";
        _startWithWindows.CheckedChanged += (_, _) =>
        {
            if (!_updatingStartupControl && !_startupCheckRequired)
                _preferredStartWithWindows = _startWithWindows.Checked;
        };

        _checkForUpdates.AutoSize = true;
        _checkForUpdates.Checked = current.CheckForUpdates;
        _checkForUpdates.Location = new Point(24, 165);
        _checkForUpdates.Text = _hebrew ? "בדיקה אוטומטית של עדכונים" : "Check for updates automatically";
        _updateFrequency.DropDownStyle = ComboBoxStyle.DropDownList;
        _updateFrequency.Items.AddRange(_hebrew
            ? ["יומי", "שבועי", "חודשי", "בכל כניסה ל־Windows"]
            : ["Daily", "Weekly", "Monthly", "At every Windows sign-in"]);
        _updateFrequency.SelectedIndex = (int)current.UpdateFrequency;
        _updateFrequency.Location = new Point(44, 194);
        _updateFrequency.Size = new Size(375, 28);
        _updateFrequency.Enabled = _checkForUpdates.Checked;
        _checkForUpdates.CheckedChanged += (_, _) =>
        {
            _updateFrequency.Enabled = _checkForUpdates.Checked;
            RefreshStartupOption();
        };
        _updateFrequency.SelectedIndexChanged += (_, _) => RefreshStartupOption();
        RefreshStartupOption();

        var save = new Button
        {
            Text = _hebrew ? "שמור" : "Save",
            DialogResult = DialogResult.OK,
            Location = new Point(250, 284),
            Size = new Size(86, 32)
        };
        save.Click += (_, _) =>
        {
            UpdatedSettings.Language = _language.SelectedIndex == 1 ? DisplayLanguage.Hebrew : DisplayLanguage.English;
            UpdatedSettings.StartWithWindows = _preferredStartWithWindows;
            UpdatedSettings.CheckForUpdates = _checkForUpdates.Checked;
            UpdatedSettings.UpdateFrequency = (UpdateFrequency)Math.Max(0, _updateFrequency.SelectedIndex);
        };
        var cancel = new Button
        {
            Text = _hebrew ? "ביטול" : "Cancel",
            DialogResult = DialogResult.Cancel,
            Location = new Point(343, 284),
            Size = new Size(86, 32)
        };

        Controls.AddRange([languageLabel, _language, _shortcutLabel, _startWithWindows, _checkForUpdates, _updateFrequency, save, cancel]);
        AcceptButton = save;
        CancelButton = cancel;
    }

    private void RefreshStartupOption()
    {
        var required = _checkForUpdates.Checked && _updateFrequency.SelectedIndex == (int)UpdateFrequency.EveryStartup;
        if (required != _startupCheckRequired)
        {
            _updatingStartupControl = true;
            if (required)
                _startWithWindows.Checked = true;
            else
                _startWithWindows.Checked = _preferredStartWithWindows;
            _updatingStartupControl = false;
            _startupCheckRequired = required;
        }
        _startWithWindows.Enabled = !required;
        _startWithWindows.Text = required
            ? (_hebrew ? "הפעל עם הכניסה ל־Windows (נדרש לבדיקה בכל הפעלה)" : "Start at Windows sign-in (required for startup checks)")
            : (_hebrew ? "הפעל את נהפוכו עם הכניסה ל־Windows" : "Start Nahafuchu when I sign in to Windows");
    }
}

internal sealed class AboutDialog : Form
{
    public AboutDialog(bool hebrew)
    {
        var name = hebrew ? "נהפוכו" : "Nahafuchu";
        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.1.6";
        Text = hebrew ? "אודות נהפוכו" : "About Nahafuchu";
        ClientSize = new Size(460, 275);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        RightToLeft = hebrew ? RightToLeft.Yes : RightToLeft.No;
        RightToLeftLayout = hebrew;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;

        var logo = new PictureBox
        {
            Image = Icon.ToBitmap(),
            Location = new Point(24, 22),
            Size = new Size(56, 56),
            SizeMode = PictureBoxSizeMode.StretchImage
        };
        var heading = new Label
        {
            Text = name,
            Font = new Font("Segoe UI", 18, FontStyle.Bold),
            Location = new Point(94, 28),
            Size = new Size(330, 34)
        };
        var description = new Label
        {
            Text = hebrew
                ? "תיקון טקסט שהוקלד בפריסת מקלדת שגויה. F10 ממיר את השורה או את הטקסט המסומן."
                : "Fix text typed with the wrong keyboard layout. F10 converts the current line or selected text.",
            Location = new Point(25, 100),
            Size = new Size(410, 52),
            TextAlign = ContentAlignment.MiddleCenter
        };
        var versionLabel = new Label
        {
            Text = hebrew ? $"גרסה {version}" : $"Version {version}",
            Location = new Point(25, 158),
            Size = new Size(410, 22),
            TextAlign = ContentAlignment.MiddleCenter
        };
        var copyright = new Label
        {
            Text = hebrew ? "© Oby. כל הזכויות שמורות." : "© Oby. All rights reserved.",
            Location = new Point(25, 187),
            Size = new Size(410, 22),
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.FromArgb(100, 100, 100)
        };
        var github = new Button
        {
            Text = hebrew ? "פרויקט ב־GitHub" : "Nahafuchu on GitHub",
            Location = new Point(115, 222),
            Size = new Size(150, 32)
        };
        github.Click += (_, _) => Process.Start(new ProcessStartInfo("https://github.com/oby91/Nahafuchu") { UseShellExecute = true });
        var close = new Button
        {
            Text = hebrew ? "סגור" : "Close",
            DialogResult = DialogResult.OK,
            Location = new Point(275, 222),
            Size = new Size(90, 32)
        };
        Controls.AddRange([logo, heading, description, versionLabel, copyright, github, close]);
        AcceptButton = close;
        CancelButton = close;
    }
}

internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Nahafuchu";

    public static void SetEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
            ?? throw new IOException("Could not open the current user's startup settings.");

        if (enabled)
            key.SetValue(ValueName, $"\"{Application.ExecutablePath}\"", RegistryValueKind.String);
        else if (key.GetValue(ValueName) is not null)
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}

internal sealed class KeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const int VkF10 = 0x79;
    private const uint LlkhfInjected = 0x10;

    private readonly Action _onPressed;
    private readonly Func<bool> _isEnabled;
    private readonly NativeMethods.LowLevelKeyboardProc _callback;
    private readonly IntPtr _hook;
    private bool _f10Held;

    public KeyboardHook(Action onPressed, Func<bool> isEnabled)
    {
        _onPressed = onPressed;
        _isEnabled = isEnabled;
        _callback = HookCallback;
        _hook = NativeMethods.SetWindowsHookEx(WhKeyboardLl, _callback, IntPtr.Zero, 0);
        if (_hook == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var data = Marshal.PtrToStructure<NativeMethods.KbdLlHookStruct>(lParam);
            if (data.VkCode == VkF10 && !NativeInput.AnyModifierDown())
            {
                var message = wParam.ToInt32();
                if (message is WmKeyDown or WmSysKeyDown)
                {
                    if (!_isEnabled())
                        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
                    _f10Held = true;
                }
                else if (message is WmKeyUp or WmSysKeyUp)
                {
                    var shouldRun = _f10Held;
                    _f10Held = false;
                    if (shouldRun)
                    {
                        _onPressed();
                        return new IntPtr(1);
                    }
                    return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
                }

                return new IntPtr(1);
            }
        }

        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
            NativeMethods.UnhookWindowsHookEx(_hook);
    }
}

internal sealed class FocusSnapshot
{
    private readonly IntPtr _foregroundWindow;
    private readonly int _processId;
    private readonly string _className;

    public bool IsEditable { get; }
    public bool HasSelection { get; }
    public bool RequiresSelectionProbe { get; }
    public string Description { get; }
    public IntPtr ForegroundWindow => _foregroundWindow;

    private FocusSnapshot(IntPtr foregroundWindow, int processId, string className, bool isEditable, bool hasSelection, bool requiresSelectionProbe, string description)
    {
        _foregroundWindow = foregroundWindow;
        _processId = processId;
        _className = className;
        IsEditable = isEditable;
        HasSelection = hasSelection;
        RequiresSelectionProbe = requiresSelectionProbe;
        Description = description;
    }

    public static async Task<FocusSnapshot?> TryCaptureAsync()
    {
        const int maxAttempts = 8;
        const int retryDelayMilliseconds = 50;
        var foregroundWindow = NativeMethods.GetForegroundWindow();
        if (foregroundWindow == IntPtr.Zero)
            return null;

        FocusSnapshot? lastSnapshot = null;
        string? lastExceptionType = null;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (NativeMethods.GetForegroundWindow() != foregroundWindow)
            {
                Diagnostics.Write("F10 focus detection stopped because the foreground window changed.");
                return null;
            }

            try
            {
                var element = AutomationElement.FocusedElement;
                if (element is not null)
                {
                    var editor = FindEditableElement(element);
                    var hasSelection = HasTextSelection(editor ?? element);
                    var requiresSelectionProbe = editor is not null
                        && !editor.TryGetCurrentPattern(TextPattern.Pattern, out _);
                    var description = DescribeFocusPath(element, editor);
                    lastSnapshot = new FocusSnapshot(
                        foregroundWindow,
                        element.Current.ProcessId,
                        element.Current.ClassName,
                        editor is not null,
                        hasSelection,
                        requiresSelectionProbe,
                        description);

                    if (lastSnapshot.IsEditable)
                    {
                        if (attempt > 0)
                            Diagnostics.Write($"Focused editor became available after {attempt + 1} focus checks.");
                        return lastSnapshot;
                    }
                }
            }
            catch (Exception exception) when (exception is ElementNotAvailableException or COMException)
            {
                lastExceptionType = exception.GetType().Name;
            }

            if (attempt < maxAttempts - 1)
                await Task.Delay(retryDelayMilliseconds);
        }

        if (lastSnapshot is null)
            Diagnostics.Write($"F10 focus detection found no focused element after {maxAttempts} checks{(lastExceptionType is null ? "." : $" ({lastExceptionType}).")}");
        else
            Diagnostics.Write($"F10 focus detection found no editable field after {maxAttempts} checks ({lastSnapshot.Description}).");

        return lastSnapshot;
    }

    public bool IsStillActive()
    {
        if (NativeMethods.GetForegroundWindow() != _foregroundWindow)
            return false;

        var element = AutomationElement.FocusedElement;
        return element is not null
            && element.Current.ProcessId == _processId
            && element.Current.ClassName == _className
            && FindEditableElement(element) is not null;
    }

    public string? TryGetSelectedText()
    {
        var focused = AutomationElement.FocusedElement;
        if (focused is null
            || NativeMethods.GetForegroundWindow() != _foregroundWindow
            || focused.Current.ProcessId != _processId)
        {
            return null;
        }

        var element = FindEditableElement(focused);
        if (element is null || !element.TryGetCurrentPattern(TextPattern.Pattern, out var textObject))
            return null;

        var selected = ((TextPattern)textObject).GetSelection()
            .Select(range => range.GetText(-1))
            .Where(text => !string.IsNullOrEmpty(text));

        var result = string.Concat(selected);
        return string.IsNullOrEmpty(result) ? null : result;
    }

    public string? TryGetEditorText()
    {
        var focused = AutomationElement.FocusedElement;
        if (focused is null
            || NativeMethods.GetForegroundWindow() != _foregroundWindow
            || focused.Current.ProcessId != _processId)
        {
            return null;
        }

        var element = FindEditableElement(focused);
        if (element is null)
            return null;

        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObject)
            && !((ValuePattern)valueObject).Current.IsReadOnly)
        {
            return ((ValuePattern)valueObject).Current.Value;
        }

        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var textObject))
            return ((TextPattern)textObject).DocumentRange.GetText(-1);

        return null;
    }

    private static bool IsEditableElement(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObject))
        {
            var valuePattern = (ValuePattern)valueObject;
            if (!valuePattern.Current.IsReadOnly && element.Current.IsEnabled)
                return true;
        }

        if (element.TryGetCurrentPattern(TextPattern.Pattern, out _)
            && element.Current.IsKeyboardFocusable
            && element.Current.IsEnabled)
        {
            return true;
        }

        return element.Current.ControlType == ControlType.Edit
            && element.Current.IsKeyboardFocusable
            && element.Current.IsEnabled;
    }

    private static AutomationElement? FindEditableElement(AutomationElement focusedElement)
    {
        return FindEditableElement(focusedElement, TreeWalker.ControlViewWalker)
            ?? FindEditableElement(focusedElement, TreeWalker.RawViewWalker)
            ?? FindWhatsAppEditor(focusedElement);
    }

    private static AutomationElement? FindEditableElement(AutomationElement focusedElement, TreeWalker walker)
    {
        var processId = focusedElement.Current.ProcessId;
        AutomationElement? current = focusedElement;

        for (var depth = 0; current is not null && depth <= 8; depth++)
        {
            if (IsEditableElement(current))
                return current;

            var parent = walker.GetParent(current);
            if (parent is null || parent.Current.ProcessId != processId)
                break;

            current = parent;
        }

        return null;
    }

    private static AutomationElement? FindWhatsAppEditor(AutomationElement focusedElement)
    {
        try
        {
            var window = NativeMethods.GetForegroundWindow();
            NativeMethods.GetWindowThreadProcessId(window, out var windowProcessId);
            using var process = Process.GetProcessById((int)windowProcessId);
            var windowTitle = new StringBuilder(256);
            NativeMethods.GetWindowText(window, windowTitle, windowTitle.Capacity);
            if (!process.ProcessName.StartsWith("WhatsApp", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(windowTitle.ToString(), "WhatsApp", StringComparison.OrdinalIgnoreCase))
                return null;

            var processId = focusedElement.Current.ProcessId;
            AutomationElement? current = focusedElement;
            for (var depth = 0; current is not null && depth <= 8; depth++)
            {
                if (current.Current.ProcessId != processId)
                    break;

                var className = current.Current.ClassName;
                if (current.Current.IsEnabled
                    && (className.Contains("EditorClass", StringComparison.OrdinalIgnoreCase)
                        || current.Current.ControlType == ControlType.Edit
                        || (current.Current.ControlType == ControlType.Pane
                            && string.Equals(className, "Microsoft.UI.Content.DesktopChildSiteBridge", StringComparison.Ordinal))))
                {
                    Diagnostics.Write($"WhatsApp editor fallback accepted: class={className}, control={current.Current.ControlType.ProgrammaticName}.");
                    return current;
                }

                current = TreeWalker.RawViewWalker.GetParent(current);
            }
        }
        catch (Exception exception)
        {
            Diagnostics.Write($"WhatsApp editor fallback unavailable: {exception.GetType().Name}.");
        }

        return null;
    }

    private static string DescribeFocusPath(AutomationElement focusedElement, AutomationElement? editor)
    {
        var processId = focusedElement.Current.ProcessId;
        var details = new List<string>();
        var current = focusedElement;
        for (var depth = 0; current is not null && depth <= 8; depth++)
        {
            if (current.Current.ProcessId != processId)
                break;

            var hasValue = current.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObject);
            var valueReadOnly = hasValue && ((ValuePattern)valueObject).Current.IsReadOnly;
            var hasText = current.TryGetCurrentPattern(TextPattern.Pattern, out _);
            details.Add($"{current.Current.ControlType.ProgrammaticName}/{current.Current.ClassName}, focusable={current.Current.IsKeyboardFocusable}, enabled={current.Current.IsEnabled}, value={hasValue}:{valueReadOnly}, text={hasText}");
            if (editor is not null && ReferenceEquals(current, editor))
                break;

            current = TreeWalker.RawViewWalker.GetParent(current);
        }

        return $"process={processId}; focus path=[{string.Join(" > ", details)}]";
    }

    private static bool HasTextSelection(AutomationElement element)
    {
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var textObject))
            return false;

        var ranges = ((TextPattern)textObject).GetSelection();
        return ranges.Any(range => !string.IsNullOrEmpty(range.GetText(1)));
    }
}

internal static class Diagnostics
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nahafuchu",
        "Nahafuchu.log");

    public static void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}

internal static class ClipboardExchange
{
    public static async Task<string?> CopyFreshTextAsync(FocusSnapshot focus, int maxAttempts = 50, bool reportTimeout = true)
    {
        var marker = $"Nahafuchu:{Guid.NewGuid():N}";
        Clipboard.SetText(marker);
        var markerSequence = NativeMethods.GetClipboardSequenceNumber();

        NativeInput.PressChord(Keys.ControlKey, Keys.C);

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            await Task.Delay(20);

            if (NativeMethods.GetClipboardSequenceNumber() == markerSequence)
                continue;

            if (!focus.IsStillActive())
            {
                Diagnostics.Write("Clipboard changed, but the focused editor no longer matched.");
                return null;
            }

            if (!Clipboard.ContainsText())
                return null;

            var text = Clipboard.GetText();
            return text == marker ? null : text;
        }

        if (reportTimeout)
            Diagnostics.Write("Clipboard sequence number did not change after synthetic Ctrl+C.");
        return null;
    }

    public static async Task PasteTextAsync(string text, FocusSnapshot focus)
    {
        var before = focus.TryGetEditorText();
        Clipboard.SetText(text);
        NativeInput.PressChord(Keys.ControlKey, Keys.V);

        if (before is not null)
        {
            for (var attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(20);
                var current = focus.TryGetEditorText();
                if (current is not null
                    && current != before
                    && current.Contains(text, StringComparison.Ordinal))
                {
                    Diagnostics.Write("Observed the converted text in the editor after paste.");
                    await Task.Delay(150);
                    return;
                }
            }

            Diagnostics.Write("Editor text did not report a change within the paste deadline.");
        }

        await Task.Delay(750);
    }
}

internal sealed class ClipboardSnapshot
{
    private readonly Dictionary<string, object> _data = new(StringComparer.Ordinal);

    public static ClipboardSnapshot Capture()
    {
        var snapshot = new ClipboardSnapshot();
        var source = Clipboard.GetDataObject();
        if (source is null)
            return snapshot;

        foreach (var format in source.GetFormats(false))
        {
            try
            {
                var value = source.GetData(format, false);
                if (value is not null)
                    snapshot._data[format] = value;
            }
            catch (ExternalException)
            {
            }
        }

        return snapshot;
    }

    public void Restore()
    {
        try
        {
            var restored = new DataObject();
            foreach (var item in _data)
                restored.SetData(item.Key, false, item.Value);

            Clipboard.SetDataObject(restored, true, 3, 30);
        }
        catch (ExternalException)
        {
        }
    }
}

internal static class KeyboardLayoutConverter
{
    private const string EnglishKeys = "qwertyuiop[]asdfghjkl;'zxcvbnm,./";
    private const string HebrewKeys = "/'קראטוןםפ][שדגכעיחלךף,זסבהנמצתץ.";

    private static readonly IReadOnlyDictionary<char, char> EnglishToHebrew =
        EnglishKeys.Zip(HebrewKeys).ToDictionary(pair => pair.First, pair => pair.Second);

    private static readonly IReadOnlyDictionary<char, char> HebrewToEnglish =
        HebrewKeys.Zip(EnglishKeys).ToDictionary(pair => pair.First, pair => pair.Second);

    public static string Convert(string input)
    {
        var output = new StringBuilder(input.Length);
        foreach (var character in input)
        {
            var lookup = char.IsAsciiLetterUpper(character)
                ? char.ToLowerInvariant(character)
                : character;
            var map = IsHebrewLetter(character)
                ? HebrewToEnglish
                : IsLatinLetter(character)
                    ? EnglishToHebrew
                    : IsKeyboardPunctuation(character)
                        ? GetPunctuationMap(input, output.Length)
                        : null;
            output.Append(map is not null && map.TryGetValue(lookup, out var converted)
                ? converted
                : character);
        }

        return output.ToString();
    }

    public static bool TargetIsHebrew(string input)
    {
        var hebrewCount = input.Count(IsHebrewLetter);
        var latinCount = input.Count(IsLatinLetter);
        return hebrewCount <= latinCount;
    }

    private static bool IsHebrewLetter(char value) => value is >= '\u05D0' and <= '\u05EA';
    private static bool IsLatinLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool IsKeyboardPunctuation(char value) =>
        EnglishToHebrew.ContainsKey(value) || HebrewToEnglish.ContainsKey(value);

    private static IReadOnlyDictionary<char, char> GetPunctuationMap(string input, int index)
    {
        for (var distance = 1; distance < input.Length; distance++)
        {
            var before = index - distance;
            if (before >= 0)
            {
                if (IsHebrewLetter(input[before])) return HebrewToEnglish;
                if (IsLatinLetter(input[before])) return EnglishToHebrew;
            }

            var after = index + distance;
            if (after < input.Length)
            {
                if (IsHebrewLetter(input[after])) return HebrewToEnglish;
                if (IsLatinLetter(input[after])) return EnglishToHebrew;
            }
        }

        return EnglishToHebrew;
    }
}

internal static class InputLanguageSwitcher
{
    private const uint WmInputLangChangeRequest = 0x0050;
    private const ushort HebrewLanguageId = 0x040D;
    private const ushort EnglishPrimaryLanguageId = 0x0009;

    public static async Task SwitchAsync(FocusSnapshot focus, bool switchToHebrew)
    {
        if (!focus.IsStillActive())
        {
            Diagnostics.Write("Input language was not switched because editor focus changed after conversion.");
            return;
        }

        var localeId = switchToHebrew ? "0000040D" : "00000409";
        var keyboardLayout = NativeMethods.LoadKeyboardLayout(localeId, 0);
        if (keyboardLayout == IntPtr.Zero)
        {
            Diagnostics.Write($"Input language switch failed: LoadKeyboardLayout({localeId}) failed with Win32 error {Marshal.GetLastWin32Error()}.");
            return;
        }

        var requestedLanguageId = (ushort)(keyboardLayout.ToInt64() & 0xFFFF);
        var requestedPrimaryLanguageId = requestedLanguageId & 0x03FF;
        var expectedPrimaryLanguageId = switchToHebrew ? HebrewLanguageId & 0x03FF : EnglishPrimaryLanguageId;
        if (requestedPrimaryLanguageId != expectedPrimaryLanguageId)
        {
            Diagnostics.Write($"Input language switch unavailable: requested locale {localeId}, Windows returned language ID {requestedLanguageId:X4}.");
            return;
        }

        if (!NativeMethods.PostMessage(focus.ForegroundWindow, WmInputLangChangeRequest, IntPtr.Zero, keyboardLayout))
        {
            Diagnostics.Write($"Input language switch request failed with Win32 error {Marshal.GetLastWin32Error()}.");
            return;
        }

        Diagnostics.Write($"Requested input language switch to {(switchToHebrew ? "Hebrew" : "English")} after conversion.");
        var threadId = NativeMethods.GetWindowThreadProcessId(focus.ForegroundWindow, out _);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(50);
            var activeLayout = NativeMethods.GetKeyboardLayout(threadId);
            var activeLanguageId = (ushort)(activeLayout.ToInt64() & 0xFFFF);
            var activePrimaryLanguageId = activeLanguageId & 0x03FF;
            if (activePrimaryLanguageId == expectedPrimaryLanguageId)
            {
                Diagnostics.Write($"Verified active input language: {(switchToHebrew ? "Hebrew" : "English")} (layout {activeLanguageId:X4}).");
                return;
            }
        }

        Diagnostics.Write($"Input language request was posted, but Windows did not report the requested language for target thread {threadId}.");
    }
}

internal static class NativeInput
{
    public static bool AnyModifierDown() =>
        IsDown(Keys.ControlKey) || IsDown(Keys.ShiftKey) || IsDown(Keys.Menu)
        || IsDown(Keys.LWin) || IsDown(Keys.RWin);

    public static void PressKey(Keys key)
    {
        var sequence = key switch
        {
            Keys.Home => "{HOME}",
            Keys.End => "{END}",
            _ => throw new NotSupportedException($"Unsupported key: {key}")
        };

        System.Windows.Forms.SendKeys.SendWait(sequence);
        Diagnostics.Write($"SendKeys sent {sequence}.");
    }

    public static void PressChord(Keys modifier, Keys key)
    {
        if (modifier == Keys.ControlKey && key is Keys.C or Keys.V)
        {
            NativeMethods.KeybdEvent((byte)Keys.ControlKey, 0, 0, UIntPtr.Zero);
            Thread.Sleep(12);
            NativeMethods.KeybdEvent((byte)key, 0, 0, UIntPtr.Zero);
            Thread.Sleep(12);
            NativeMethods.KeybdEvent((byte)key, 0, 2, UIntPtr.Zero);
            Thread.Sleep(12);
            NativeMethods.KeybdEvent((byte)Keys.ControlKey, 0, 2, UIntPtr.Zero);
            Diagnostics.Write($"keybd_event sent Control+{key}.");
            return;
        }

        var sequence = (modifier, key) switch
        {
            (Keys.ShiftKey, Keys.End) => "+{END}",
            _ => throw new NotSupportedException($"Unsupported chord: {modifier}+{key}")
        };

        System.Windows.Forms.SendKeys.SendWait(sequence);
        Diagnostics.Write($"SendKeys sent {sequence}.");
    }

    private static bool IsDown(Keys key) => (NativeMethods.GetAsyncKeyState((int)key) & 0x8000) != 0;

}

internal static class NativeMethods
{
    internal delegate IntPtr LowLevelKeyboardProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    internal struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetWindowsHookEx(int hookId, LowLevelKeyboardProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint SendInput(uint inputCount, Input[] inputs, int inputSize);

    [DllImport("user32.dll", EntryPoint = "keybd_event")]
    internal static extern void KeybdEvent(byte virtualKey, byte scanCode, uint flags, UIntPtr extraInfo);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr LoadKeyboardLayout(string layoutId, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern short VkKeyScanEx(char character, IntPtr keyboardLayout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern int ToUnicodeEx(uint virtualKey, uint scanCode, byte[] keyboardState, StringBuilder buffer, int bufferSize, uint flags, IntPtr keyboardLayout);
}
