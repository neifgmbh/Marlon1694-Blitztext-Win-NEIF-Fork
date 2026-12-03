using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Blitztext.Core.Codeword;
using Blitztext.Core.Workflows;
using Blitztext.Windows.App;
using static Blitztext.Windows.Interop.NativeMethods;

namespace Blitztext.Windows.UI;

/// <summary>
/// A small pill at the bottom of the screen while Blitztext records or writes, so the
/// recording is visible wherever you type. Lilac bars follow the voice; while recording, a
/// click stops it. The window never takes the focus, so the text still lands in the app you
/// are typing in.
/// </summary>
public partial class RecordingPillWindow : Window
{
    private readonly AppState _app;
    private TrayStatus _status = TrayStatus.IdleStatus;
    private int _transition;
    private bool _hiding;
    // NEIF-Anpassung: cancel gesture. Running while the bar fills, flashing once it cancelled.
    private bool _cancelGestureRunning;
    private bool _cancelFlash;
    // NEIF-Anpassung: codeword mode, see CodewordIndicator.
    private CodewordIndicatorState _codeword = CodewordIndicatorState.Hidden;
    private readonly System.Windows.Threading.DispatcherTimer _voiceTimer;
    private CodewordVoiceTone _voiceTone = CodewordVoiceTone.Quiet;

    public RecordingPillWindow(AppState app)
    {
        InitializeComponent();
        _app = app;
        Bars.Level = () => _app.ActiveWorkflow?.AudioLevel ?? 0;
        app.PropertyChanged += OnAppChanged;
        // NEIF-Anpassung
        app.CancelGestureStarted += OnCancelGestureStarted;
        app.CancelGestureEnded += OnCancelGestureEnded;
        app.CodewordIndicated += OnCodeword;
        CodewordBars.Level = () => _app.CodewordLevel;
        _voiceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _voiceTimer.Tick += (_, _) => UpdateVoiceTone();
        SourceInitialized += (_, _) => MakeNonActivating();
    }

    private void OnAppChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppState.Status)) Update(_app.Status);
        else if (e.PropertyName is nameof(AppState.Settings) or nameof(AppState.SettingsRevision)) Update(_status);
    }

    private void Update(TrayStatus status)
    {
        _status = status;
        if (!_app.Settings.ShowsRecordingIndicator)
        {
            HideNow();
            return;
        }
        // NEIF-Anpassung: the red flash hides the pill itself; an undecided gesture keeps it up.
        if (status is TrayStatus.Recording)
        {
            _cancelFlash = false;
            if (!_cancelGestureRunning) ResetCancelBar();
        }
        else if (_cancelFlash)
        {
            return;
        }
        else if (_cancelGestureRunning)
        {
            if (status is TrayStatus.Processing) ShowView(ProcessingView);
            else if (status is TrayStatus.Success) ShowView(DoneView);
            return;
        }
        switch (status)
        {
            case TrayStatus.Recording recording:
                ModeGlyph.Text = recording.Type.Glyph();
                ShowView(RecordingView);
                // A new recording picks the screen you work on now; Strg+Win+→ cancels within a moment.
                ShowAfter(placing: !IsVisible || _hiding, delay: IsVisible ? 0 : 120);
                break;
            case TrayStatus.Processing:
                ShowView(ProcessingView);
                ShowAfter(placing: !IsVisible, delay: 0);
                break;
            case TrayStatus.Success:
                if (!IsVisible || _hiding) return;
                ShowView(DoneView);
                HideAfter(TimeSpan.FromMilliseconds(900));
                break;
            default:
                // NEIF-Anpassung: a codeword recording that runs meanwhile keeps the pill.
                if (CodewordRecordingShown)
                {
                    ShowCodeword(_codeword);
                    break;
                }
                HideAfter(TimeSpan.Zero);
                break;
        }
    }

    private void ShowView(FrameworkElement view)
    {
        RecordingView.Visibility = view == RecordingView ? Visibility.Visible : Visibility.Collapsed;
        ProcessingView.Visibility = view == ProcessingView ? Visibility.Visible : Visibility.Collapsed;
        DoneView.Visibility = view == DoneView ? Visibility.Visible : Visibility.Collapsed;
        CodewordView.Visibility = view == CodewordView ? Visibility.Visible : Visibility.Collapsed;
        if (view != CodewordView) _voiceTimer.Stop();
    }

    private async void ShowAfter(bool placing, int delay)
    {
        var current = ++_transition;
        _hiding = false;
        if (delay > 0)
        {
            await Task.Delay(delay);
            if (current != _transition) return;
        }
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
            placing = true;
        }
        if (placing) Place();
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
    }

    private async void HideAfter(TimeSpan delay)
    {
        if (!IsVisible) return;
        var current = ++_transition;
        _hiding = true;
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
            if (current != _transition) return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(250));
        fade.Completed += (_, _) =>
        {
            if (current != _transition) return;
            _hiding = false;
            Hide();
            // NEIF-Anpassung
            _cancelFlash = false;
            ResetCancelBar();
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private void HideNow()
    {
        _transition++;
        _hiding = false;
        BeginAnimation(OpacityProperty, null);
        Hide();
        // NEIF-Anpassung
        _cancelFlash = false;
        ResetCancelBar();
    }

    // MARK: - Cancel gesture

    // NEIF-Anpassung: cancel gesture in hold mode, see AppState.CancelGestureStarted.

    private void OnCancelGestureStarted(TimeSpan remaining)
    {
        if (!_app.Settings.ShowsRecordingIndicator) return;
        _cancelGestureRunning = true;
        _cancelFlash = false;
        CancelFill.BeginAnimation(OpacityProperty, null);
        CancelFill.Opacity = 1;
        CancelFill.Fill = (System.Windows.Media.Brush)Resources["CancelProgress"];
        CancelLayer.Visibility = Visibility.Visible;
        CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, new DoubleAnimation(0, 1, remaining));
        if (!IsVisible || _hiding) ShowAfter(placing: !IsVisible, delay: 0);
    }

    private void OnCancelGestureEnded(bool cancelled)
    {
        if (!_cancelGestureRunning) return;
        _cancelGestureRunning = false;
        if (!cancelled)
        {
            ResetCancelBar();
            Update(_status);
            return;
        }
        // Full and red for a moment, then gone.
        _cancelFlash = true;
        CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
        CancelScale.ScaleX = 1;
        CancelFill.Fill = (System.Windows.Media.Brush)Resources["CancelDone"];
        CancelFill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.55, TimeSpan.FromMilliseconds(110)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(2) });
        HideAfter(TimeSpan.FromMilliseconds(480));
    }

    // MARK: - Codeword mode

    // NEIF-Anpassung: the codeword mode shows its target session, the bar that fills while the
    // closing word waits for its silence, and a green (sent) or red (thrown away, error) flash –
    // drawn like the cancel gesture. A dictation with the shortcut owns the pill while it runs.

    private bool CodewordRecordingShown => _codeword.Kind is CodewordIndicatorKind.Recording or CodewordIndicatorKind.Closing or CodewordIndicatorKind.Listening;

    private bool ShortcutOwnsPill => _status is TrayStatus.Recording or TrayStatus.Processing || _cancelGestureRunning || _cancelFlash;

    private void OnCodeword(CodewordIndicatorState state)
    {
        var wasShown = _codeword.Kind != CodewordIndicatorKind.Hidden;
        _codeword = state;
        if (!_app.Settings.ShowsRecordingIndicator || ShortcutOwnsPill) return;
        if (state.Kind == CodewordIndicatorKind.Hidden)
        {
            if (wasShown && CodewordView.Visibility == Visibility.Visible) HideAfter(TimeSpan.Zero);
            return;
        }
        ShowCodeword(state);
    }

    private void ShowCodeword(CodewordIndicatorState state)
    {
        CodewordText.Text = state.Text;
        CodewordGlyph.Text = state.Kind switch
        {
            CodewordIndicatorKind.Sent => "\uE73E",
            CodewordIndicatorKind.Cancelled => "\uE711",
            CodewordIndicatorKind.Error => "\uE7BA",
            CodewordIndicatorKind.Listening => "\uE767",
            _ => "\uE720",
        };
        ShowView(CodewordView);
        // While recording, live bars instead of the symbol: they move as soon as speech is heard.
        var live = state.Kind is CodewordIndicatorKind.Recording or CodewordIndicatorKind.Closing;
        CodewordBars.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        CodewordGlyph.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
        if (live) _voiceTimer.Start();
        else _voiceTimer.Stop();
        UpdateVoiceTone();
        switch (state.Kind)
        {
            case CodewordIndicatorKind.Recording:
                // Speech after the closing word: the bar goes back at once.
                ResetCancelBar();
                break;
            case CodewordIndicatorKind.Closing:
                CancelFill.BeginAnimation(OpacityProperty, null);
                CancelFill.Opacity = 1;
                CancelFill.Fill = (System.Windows.Media.Brush)Resources[state.CloseSends ? "CancelProgress" : "CancelDone"];
                CancelLayer.Visibility = Visibility.Visible;
                CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(0, 1, state.Countdown ?? TimeSpan.Zero));
                break;
            case CodewordIndicatorKind.Listening:
                // The follow-up window: the bar runs down the time left to answer without the codeword.
                CancelFill.BeginAnimation(OpacityProperty, null);
                CancelFill.Opacity = 1;
                CancelFill.Fill = (System.Windows.Media.Brush)Resources["CancelProgress"];
                CancelLayer.Visibility = Visibility.Visible;
                CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty,
                    new DoubleAnimation(state.CountdownStart, 0, state.Countdown ?? TimeSpan.Zero));
                break;
            default:
                // Full bar, a colour flash, then gone.
                CancelLayer.Visibility = Visibility.Visible;
                CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
                CancelScale.ScaleX = 1;
                CancelFill.Fill = (System.Windows.Media.Brush)Resources[state.Kind == CodewordIndicatorKind.Sent ? "SentDone" : "CancelDone"];
                CancelFill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0.55, TimeSpan.FromMilliseconds(110)) { AutoReverse = true, RepeatBehavior = new RepeatBehavior(2) });
                break;
        }
        if (!IsVisible || _hiding) ShowAfter(placing: !IsVisible, delay: 0);
        if (state.HideAfter is { } after)
        {
            _codeword = CodewordIndicatorState.Hidden;
            HideAfter(after);
        }
    }

    private void UpdateVoiceTone()
    {
        var tone = _app.CodewordVoiceTone;
        if (tone == _voiceTone && CodewordBars.BarBrush is not null) return;
        _voiceTone = tone;
        CodewordBars.BarBrush = (System.Windows.Media.Brush)Resources[tone switch
        {
            CodewordVoiceTone.Speaking => "VoiceSpeaking",
            CodewordVoiceTone.Own => "Lilac",
            CodewordVoiceTone.Other => "VoiceOther",
            _ => "VoiceQuiet",
        }];
    }

    private void ResetCancelBar()
    {
        CancelScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, null);
        CancelScale.ScaleX = 0;
        CancelFill.BeginAnimation(OpacityProperty, null);
        CancelFill.Opacity = 1;
        CancelLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>Bottom centre, above the taskbar, of the screen with the pointer.</summary>
    private void Place()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetCursorPos(out var cursor)) return;
        var monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var scale = GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 ? dpiX / 96.0 : 1.0;
        var width = (int)(Width * scale);
        var height = (int)(Height * scale);
        var work = info.rcWork;
        var x = work.Left + (work.Right - work.Left - width) / 2;
        var y = work.Bottom - height - (int)(4 * scale);
        SetWindowPos(hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>A tool window that is never activated, not even by a click.</summary>
    private void MakeNonActivating()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style));
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (_status is TrayStatus.Recording && _app.ActiveWorkflow is { IsRecording: true } workflow)
        {
            workflow.Stop();
        }
        e.Handled = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AppHost.IsQuitting) e.Cancel = true;
        base.OnClosing(e);
    }
}
