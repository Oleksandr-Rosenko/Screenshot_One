using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia.Platform.Storage;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using System.Linq;
using LibVLCSharp.Shared;
using LibVLCSharp.Avalonia;
using SukiUI.Controls;
using MsBox.Avalonia;

namespace ScreenShot_One_Avalonia
{
    /// <summary>
    /// Відеоредактор. 3.5.0: одна шкала (CutTimeline) і кілька вирізок за раз — вони копляться в чернетці
    /// (VideoCutPlan), видно на шкалі й у списку, при відтворенні пропускаються; файл міняється лише на «Застосувати»
    /// (усі вирізки одним проходом ffmpeg). «Готово» закриває редактор (з питанням, якщо є незастосовані вирізки).
    /// </summary>
    public partial class VideoEditorWindow : SukiWindow
    {
        private IBrush ThemeBrush(string key) => AppTheme.Brush(this, key, Brushes.Gray);

        private LibVLC? _libVLC;
        private LibVLCSharp.Shared.MediaPlayer? _mediaPlayer;
        private string _sourceFile;
        private DispatcherTimer? _timer;
        private long _lastDisplayedTime = -1;

        // Перемотка перетягуванням по шкалі: таймер не рухає лінію кадру, поки користувач її тягне
        private bool _isDraggingSlider = false;
        private bool _wasPlayingBeforeDrag = false;
        private DateTime _lastSliderSeekTime = DateTime.MinValue;

        private bool _isClosedCleanly = false;
        private bool _isNewRecording = false;
        private Exception? _playerInitError;
        private bool _isVideoKept = false;
        private bool _isVideoLoaded = false;
        private bool _isApplying = false;
        private bool _cutsDecided = false;

        private readonly VideoCutPlan _plan = new();

        private HistoryWindow? _historyOwner;
        private HistoryItem? _sourceHistoryItem;
        private bool _returnedToHistory = false;
        private string? _backupOriginalFile;

        public VideoEditorWindow(string videoPath, bool isNewRecording = false, HistoryWindow? historyOwner = null, HistoryItem? sourceItem = null)
        {
            InitializeComponent();
            _sourceFile = videoPath;
            _isNewRecording = isNewRecording;
            _historyOwner = historyOwner;
            _sourceHistoryItem = sourceItem;

            if (_historyOwner != null)
            {
                BtnBackToHistory.IsVisible = true;
                SepBackToHistory.IsVisible = true;
            }

            _plan.Changed += OnPlanChanged;
            Timeline.SelectionChanged += (start, end) =>
            {
                Timeline.SelectionStartMs = start;
                Timeline.SelectionEndMs = end;
                // Перетягуєте ручку — видно кадр на межі
                SeekTo(Math.Abs(start - _dragStartSnapshot.Start) > 0.5 ? start : end, keepPlaying: false);
                _dragStartSnapshot = (start, end);
                // Потягнули по шкалі без режиму — це і є фрагмент для вирізання
                if (_mode == CutTimelineMode.None) SetMode(CutTimelineMode.Cut);
            };
            Timeline.SeekRequested += ms => SeekTo(ms, keepPlaying: true);
            Timeline.ScrubStarted += () =>
            {
                _isDraggingSlider = true;
                _wasPlayingBeforeDrag = _mediaPlayer?.IsPlaying == true;
                if (_wasPlayingBeforeDrag) { _mediaPlayer!.Pause(); MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play; }
            };
            Timeline.ScrubEnded += () =>
            {
                _isDraggingSlider = false;
                if (_wasPlayingBeforeDrag && _mediaPlayer != null) { _mediaPlayer.Play(); MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Pause; }
            };
            // Клавіші: тунельний обробник — щоб пробіл не «натискав» кнопку у фокусі
            AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);

            try
            {
                // Спільний LibVLC (див. VlcShared): плагіни VLC завантажуються один раз на програму, а не при кожному відкритті
                _libVLC = VlcShared.Instance;
                _mediaPlayer = new LibVLCSharp.Shared.MediaPlayer(_libVLC);

                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                _timer.Tick += Timer_Tick;
            }
            catch (Exception ex)
            {
                // Діалог покажемо після відкриття вікна (до показу він губився, а редактор вічно «вантажив»)
                _playerInitError = ex;
                AppLog.Error(ex, "Відеоредактор: плеєр не ініціалізовано");
            }

            this.Opened += async (s, e) =>
            {
                try
                {
                    TxtLoading.Text = Loc.T("VEditor_Processing");
                    TxtLoading.IsVisible = true;

                    if (!string.IsNullOrEmpty(_sourceFile))
                    {
                        TxtVideoTitle.Text = Path.GetFileName(_sourceFile);

                        if (File.Exists(_sourceFile) && string.IsNullOrEmpty(_backupOriginalFile))
                        {
                            try
                            {
                                string dir = Path.GetDirectoryName(_sourceFile) ?? "";
                                string name = Path.GetFileNameWithoutExtension(_sourceFile);
                                string ext = Path.GetExtension(_sourceFile);
                                string bak = Path.Combine(dir, $"{name}_session_bak{ext}");
                                File.Copy(_sourceFile, bak, overwrite: true);
                                _backupOriginalFile = bak;
                            }
                            catch (Exception exBak)
                            {
                                AppLog.Write($"Session backup error: {exBak.Message}");
                            }
                        }
                    }

                    if (_mediaPlayer != null)
                    {
                        VideoPlayer.MediaPlayer = _mediaPlayer;
                    }

                    await WaitForFileUnlock(_sourceFile);

                    if (_libVLC == null || _mediaPlayer == null)
                    {
                        TxtLoading.Text = Loc.T("VEditor_LoadError");
                        if (_playerInitError != null) await ShowErrorDialog(Loc.T("VEditor_ErrPlayerInit"), _playerInitError);
                        return;
                    }
                    if (_isClosedCleanly) return;

                    var media = new LibVLCSharp.Shared.Media(_libVLC, _sourceFile, FromType.FromPath);
                    VlcShared.ReplaceMedia(_mediaPlayer, media);

                    _mediaPlayer.Play();

                    await Task.Delay(350);

                    if (!_isClosedCleanly)
                    {
                        _mediaPlayer.Pause();
                        MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;

                        TxtLoading.IsVisible = false;
                        _isVideoLoaded = true;
                        await WaitForLengthAsync();
                        ResetPlanForLoadedVideo();

                        _timer?.Start();
                    }
                }
                catch (Exception ex)
                {
                    TxtLoading.Text = Loc.T("VEditor_LoadError");
                    await ShowErrorDialog(Loc.T("VEditor_ErrOpen"), ex);
                }
            };

            this.Closing += (s, e) =>
            {
                // Незастосовані вирізки — питаємо (Застосувати / Відкинути / Скасувати)
                if (_plan.HasCuts && !_cutsDecided && !_isApplying)
                {
                    e.Cancel = true;
                    AskPendingCutsBeforeCloseAsync().FireAndForget("Незастосовані вирізки");
                    return;
                }
                // Новий запис закривають без «Готово» — питаємо, а не видаляємо мовчки (раніше відео просто зникало)
                if (_isNewRecording && !_isVideoKept && !_closeDecided)
                {
                    e.Cancel = true;
                    AskKeepRecordingAsync().FireAndForget("Зберегти запис?");
                    return;
                }
                CleanUpVlcBackground();
            };

            if (_mediaPlayer != null)
            {
                _mediaPlayer.EndReached += (s, e) =>
                {
                    Task.Run(() =>
                    {
                        try { _mediaPlayer?.Stop(); } catch (Exception logEx) { AppLog.Warn(logEx); }
                    });

                    Dispatcher.UIThread.Post(() =>
                    {
                        MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
                        Timeline.PositionMs = 0;
                        TxtCurrentTime.Text = "00:00.00";
                    });
                };
            }
        }

        private (double Start, double End) _dragStartSnapshot;

        private async Task WaitForLengthAsync()
        {
            for (int i = 0; i < 40 && (_mediaPlayer?.Length ?? 0) <= 0; i++) await Task.Delay(50);
        }

        /// <summary>Нове (або щойно обрізане) відео: чиста чернетка, виділення — уся довжина.</summary>
        private void ResetPlanForLoadedVideo()
        {
            double total = Math.Max(0, _mediaPlayer?.Length ?? 0);
            _plan.Reset(total);
            Timeline.DurationMs = total;
            Timeline.PositionMs = 0;
            SetMode(CutTimelineMode.None);
            TxtTotalTime.Text = "/ " + FormatTimeWithHundredths((long)total);
            TxtVideoDuration.Text = VideoCutPlan.Format(total)[..5];
        }

        private bool _closeDecided;

        private async Task AskKeepRecordingAsync()
        {
            var box = MessageBoxManager.GetMessageBoxStandard(Loc.T("VEditor_KeepTitle"), Loc.T("VEditor_KeepText"),
                MsBox.Avalonia.Enums.ButtonEnum.YesNoCancel, MsBox.Avalonia.Enums.Icon.Question);
            var answer = await box.ShowWindowDialogAsync(this);
            if (answer == MsBox.Avalonia.Enums.ButtonResult.Cancel || answer == MsBox.Avalonia.Enums.ButtonResult.None) return;
            if (answer == MsBox.Avalonia.Enums.ButtonResult.Yes) _isVideoKept = true;
            _closeDecided = true;
            Close();
        }

        /// <summary>Закрити без запитання (самоперевірка в CI): новий запис буде видалено.</summary>
        internal void CloseDiscarding()
        {
            _closeDecided = true;
            _cutsDecided = true;
            Close();
        }

        private static string FormatTimeWithHundredths(long ms)
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
            int hundredths = ts.Milliseconds / 10;
            return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{hundredths:D2}";
        }

        private void EnsurePlayerReadyForPlayback()
        {
            if (_mediaPlayer == null || _libVLC == null || string.IsNullOrEmpty(_sourceFile)) return;

            var state = _mediaPlayer.State;
            if (state == VLCState.Ended || state == VLCState.Stopped || state == VLCState.Error || _mediaPlayer.Time < 0)
            {
                try
                {
                    var media = new LibVLCSharp.Shared.Media(_libVLC, _sourceFile, FromType.FromPath);
                    VlcShared.ReplaceMedia(_mediaPlayer, media);
                }
                catch (Exception ex)
                {
                    AppLog.Write($"EnsurePlayerReadyForPlayback error: {ex.Message}");
                }
            }
        }

        private async Task ShowErrorDialog(string title, Exception ex)
        {
            try
            {
                string details = Loc.F("VEditor_ErrorDetails", title, _sourceFile, ex.GetType().FullName, ex.Message, ex.StackTrace);
                if (ex.InnerException != null) details += $"\n\nInner Exception: {ex.InnerException.Message}\n{ex.InnerException.StackTrace}";

                var box = MessageBoxManager.GetMessageBoxStandard(Loc.T("VEditor_CriticalTitle"), details);
                await box.ShowWindowDialogAsync(this);
            }
            catch
            {
                AppLog.Write($"[CRITICAL ERROR] {title}: {ex}");
            }
        }

        private async Task WaitForFileUnlock(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) return;

            // For existing recordings (e.g. opened from History), the file is already finished
            if (!_isNewRecording)
            {
                if (File.Exists(filePath)) return;
            }

            for (int i = 0; i < 30; i++)
            {
                try
                {
                    if (File.Exists(filePath) && IsFileReady(filePath)) return;
                }
                catch (Exception logEx) { AppLog.Warn(logEx); }
                await Task.Delay(100);
            }
        }

        private bool IsFileReady(string filename)
        {
            try
            {
                using (FileStream stream = File.Open(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    return stream.Length > 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private void CleanUpVlcBackground()
        {
            if (_isClosedCleanly) return;
            _isClosedCleanly = true;
            _isVideoLoaded = false;
            _timer?.Stop();

            try
            {
                var player = _mediaPlayer;

                if (VideoPlayer != null) VideoPlayer.MediaPlayer = null;

                _mediaPlayer = null;
                _libVLC = null;

                Task.Run(() =>
                {
                    try
                    {
                        if (player != null)
                        {
                            if (player.IsPlaying) player.Stop();
                            player.Media?.Dispose();
                            player.Dispose();
                        }
                        // LibVLC спільний на всю програму (VlcShared) — тут його не звільняємо
                    }
                    catch (Exception logEx) { AppLog.Warn(logEx); }
                });
            }
            catch (Exception logEx) { AppLog.Warn(logEx); }
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            try
            {
                if (_isClosedCleanly || !_isVideoLoaded || _mediaPlayer == null) return;
                if (_isDraggingSlider) return;
                // Щойно перемотали, а VLC ще не оновив Time — не повертаємо лінію кадру на старе місце
                if (!_mediaPlayer.IsPlaying && (DateTime.Now - _lastSliderSeekTime).TotalMilliseconds < 150) return;

                long current = _mediaPlayer.Time;
                long total = _mediaPlayer.Length;
                if (total <= 0) return;

                // Перегляд результату: вирізане пропускаємо, поки відео грає.
                // VLC оновлює Time із запізненням — ту саму перемотку не повторюємо 400 мс (інакше картинка смикається)
                if (_mediaPlayer.IsPlaying && _plan.SkipTarget(current) is double skip
                    && !(Math.Abs(skip - _lastSkipTarget) < 1 && (DateTime.Now - _lastSkipAt).TotalMilliseconds < 400))
                {
                    _lastSkipTarget = skip;
                    _lastSkipAt = DateTime.Now;
                    if (skip >= total - 150)
                    {
                        _mediaPlayer.Pause();
                        MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
                        current = (long)(_plan.KeptSegments().FirstOrDefault().Start);
                        _mediaPlayer.Time = current;
                    }
                    else
                    {
                        _mediaPlayer.Time = (long)skip;
                        current = (long)skip;
                    }
                }

                // Кінець відео при звичайному відтворенні
                if ((current >= total - 150 || _mediaPlayer.State == VLCState.Ended) && _mediaPlayer.IsPlaying)
                {
                    _mediaPlayer.Pause();
                    _mediaPlayer.Time = 0;
                    Timeline.PositionMs = 0;
                    TxtCurrentTime.Text = "00:00.00";
                    MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
                    return;
                }

                if (!_mediaPlayer.IsPlaying && _mediaPlayer.State != VLCState.Opening && _mediaPlayer.State != VLCState.Buffering
                    && MainPlayIcon.Kind != Material.Icons.MaterialIconKind.Play)
                    MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;

                if (!_mediaPlayer.IsPlaying && current == _lastDisplayedTime) return;
                _lastDisplayedTime = current;

                if (total - current < 150) current = total;
                Timeline.PositionMs = current;
                TxtCurrentTime.Text = FormatTimeWithHundredths(current);
            }
            catch (Exception ex)
            {
                AppLog.Write($"Timer error: {ex}");
            }
        }

        /// <summary>Перемотати на мілісекунду (шкала, кнопки ±5 с, «Початок/Кінець тут»).</summary>
        private void SeekTo(double ms, bool keepPlaying)
        {
            if (!_isVideoLoaded || _mediaPlayer == null || _mediaPlayer.Length <= 0) return;
            EnsurePlayerReadyForPlayback();
            long target = (long)Math.Clamp(ms, 0, _mediaPlayer.Length);
            if (!keepPlaying && _mediaPlayer.IsPlaying)
            {
                _mediaPlayer.Pause();
                MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
            }
            // Не частіше ніж раз на 60 мс (перетягування ручки чи шкали дає десятки подій на секунду — VLC не встигає
            // й смикається); останню позицію доперемотуємо, щойно рух зупинився
            if ((DateTime.Now - _lastSliderSeekTime).TotalMilliseconds > 60)
            {
                _lastSliderSeekTime = DateTime.Now;
                _mediaPlayer.Time = target;
                _pendingSeekMs = -1;
            }
            else
            {
                _pendingSeekMs = target;
                _seekTrail ??= CreateSeekTrail();
                _seekTrail.Stop();
                _seekTrail.Start();
            }
            Timeline.PositionMs = target;
            TxtCurrentTime.Text = FormatTimeWithHundredths(target);
        }

        private long _pendingSeekMs = -1;
        private DispatcherTimer? _seekTrail;
        private double _lastSkipTarget = -1;
        private DateTime _lastSkipAt = DateTime.MinValue;

        private DispatcherTimer CreateSeekTrail()
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                if (_pendingSeekMs < 0 || _mediaPlayer == null || !_isVideoLoaded) return;
                _lastSliderSeekTime = DateTime.Now;
                _mediaPlayer.Time = _pendingSeekMs;
                _pendingSeekMs = -1;
            };
            return t;
        }

        private double CurrentMs => _mediaPlayer?.Time > 0 ? _mediaPlayer.Time : Timeline.PositionMs;

        private void BtnRewind5_Click(object? sender, RoutedEventArgs e) => SeekTo(CurrentMs - 5000, keepPlaying: true);
        private void BtnForward5_Click(object? sender, RoutedEventArgs e) => SeekTo(CurrentMs + 5000, keepPlaying: true);

        private void BtnPlayPause_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                if (!_isVideoLoaded || _mediaPlayer == null) return;

                if (_mediaPlayer.IsPlaying)
                {
                    _mediaPlayer.Pause();
                    MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
                    return;
                }
                EnsurePlayerReadyForPlayback();
                long total = _mediaPlayer.Length;
                long current = _mediaPlayer.Time;
                if (current >= total - 250 || current < 0)
                {
                    _mediaPlayer.Time = 0;
                    Timeline.PositionMs = 0;
                    TxtCurrentTime.Text = "00:00.00";
                }
                _mediaPlayer.Play();
                MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Pause;
            }
            catch (Exception ex)
            {
                _ = ShowErrorDialog(Loc.T("VEditor_ErrPlayback"), ex);
            }
        }

        // ---- Виділення й вирізки (3.5.0) ----

        // ---- Режими (3.5.2): кнопка вмикає режим — фрагмент з'являється на шкалі, його підлаштовують і підтверджують ----

        private CutTimelineMode _mode = CutTimelineMode.None;

        private void SetMode(CutTimelineMode mode)
        {
            _mode = mode;
            Timeline.Mode = mode;
            if (mode == CutTimelineMode.None)
            {
                Timeline.SelectionStartMs = 0;
                Timeline.SelectionEndMs = 0;
                _dragStartSnapshot = (0, 0);
            }
            IdleActions.IsVisible = mode == CutTimelineMode.None;
            ConfirmActions.IsVisible = mode != CutTimelineMode.None;
            if (mode != CutTimelineMode.None)
            {
                bool cut = mode == CutTimelineMode.Cut;
                TxtConfirmMode.Text = Loc.T(cut ? "VEditor_ConfirmCut" : "VEditor_ConfirmTrim");
                IconConfirmMode.Kind = cut ? Material.Icons.MaterialIconKind.ContentCut : Material.Icons.MaterialIconKind.Check;
                BtnConfirmMode.Background = ThemeBrush(cut ? "DangerBrush" : "AccentBrush");
            }
            UpdateHint();
        }

        /// <summary>Увійти в режим: якщо фрагмента ще немає — ставимо його біля поточного кадру.</summary>
        private void EnterMode(CutTimelineMode mode)
        {
            if (!_isVideoLoaded || _isApplying || Timeline.DurationMs <= 0) return;
            double dur = Timeline.DurationMs;
            if (!Timeline.HasSelection)
            {
                if (mode == CutTimelineMode.Cut)
                {
                    double len = Math.Clamp(dur * 0.1, 1000, 10000);
                    double start = Math.Clamp(CurrentMs, 0, Math.Max(0, dur - len));
                    Timeline.SelectionStartMs = start;
                    Timeline.SelectionEndMs = Math.Min(dur, start + len);
                }
                else
                {
                    Timeline.SelectionStartMs = dur * 0.1;
                    Timeline.SelectionEndMs = dur * 0.9;
                }
                _dragStartSnapshot = (Timeline.SelectionStartMs, Timeline.SelectionEndMs);
            }
            SetMode(mode);
        }

        private void UpdateHint()
        {
            string key = _mode switch
            {
                CutTimelineMode.Cut => "VEditor_HintCut",
                CutTimelineMode.Trim => "VEditor_HintTrim",
                _ => _plan.HasCuts ? "VEditor_HintMore" : "VEditor_HintStart",
            };
            TxtHint.Text = Loc.T(key);
            IconHint.Foreground = ThemeBrush(_mode == CutTimelineMode.Cut ? "DangerBrush" : "AccentBrush");
            HintPanel.BorderBrush = _mode == CutTimelineMode.None ? ThemeBrush("PanelBorderBrush") : ThemeBrush(_mode == CutTimelineMode.Cut ? "DangerBrush" : "AccentBrush");
        }

        /// <summary>«Початок тут» / «Кінець тут»: межа фрагмента — на поточному кадрі (без режиму — вмикає вирізання).</summary>
        private void BtnSetStartHere_Click(object? sender, RoutedEventArgs e)
        {
            if (_mode == CutTimelineMode.None) EnterMode(CutTimelineMode.Cut);
            double t = CurrentMs;
            if (t >= Timeline.SelectionEndMs) Timeline.SelectionEndMs = Timeline.DurationMs;
            Timeline.SelectionStartMs = Math.Min(t, Timeline.DurationMs - VideoCutPlan.MinPieceMs);
        }

        private void BtnSetEndHere_Click(object? sender, RoutedEventArgs e)
        {
            if (_mode == CutTimelineMode.None) EnterMode(CutTimelineMode.Cut);
            double t = CurrentMs;
            if (t <= Timeline.SelectionStartMs) Timeline.SelectionStartMs = 0;
            Timeline.SelectionEndMs = Math.Max(t, VideoCutPlan.MinPieceMs);
        }

        private void BtnCutSelection_Click(object? sender, RoutedEventArgs e)
        {
            if (_mode == CutTimelineMode.Cut) ConfirmMode();
            else EnterMode(CutTimelineMode.Cut);
        }

        private void BtnTrimEdges_Click(object? sender, RoutedEventArgs e)
        {
            if (_mode == CutTimelineMode.Trim) ConfirmMode();
            else EnterMode(CutTimelineMode.Trim);
        }

        private void BtnConfirmMode_Click(object? sender, RoutedEventArgs e) => ConfirmMode();
        private void BtnExitMode_Click(object? sender, RoutedEventArgs e) => SetMode(CutTimelineMode.None);

        /// <summary>«Вирізати» / «Обрізати» в режимі: фрагмент — у чернетку, режим закривається.</summary>
        private void ConfirmMode()
        {
            if (_mode == CutTimelineMode.None || _isApplying) return;
            bool ok = _mode == CutTimelineMode.Cut
                ? _plan.AddCut(Timeline.SelectionStartMs, Timeline.SelectionEndMs)
                : _plan.TrimEdges(Timeline.SelectionStartMs, Timeline.SelectionEndMs);
            if (!ok) { ShowToast(Loc.T("VEditor_CutTooMuch")); return; }
            SetMode(CutTimelineMode.None);
        }

        private void BtnUndoCut_Click(object? sender, RoutedEventArgs e) => _plan.Undo();

        private void OnPlanChanged()
        {
            UpdateHint();
            Timeline.Cuts = _plan.Cuts.ToList();
            BtnUndoCut.IsEnabled = _plan.CanUndo;
            CutsPanel.IsVisible = _plan.HasCuts;

            CutChips.Children.Clear();
            for (int i = 0; i < _plan.Cuts.Count; i++)
            {
                var (s, e) = _plan.Cuts[i];
                int index = i;
                var close = new Button
                {
                    Classes = { "Basic" }, Padding = new Thickness(2), MinHeight = 0, MinWidth = 0, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Content = new Material.Icons.Avalonia.MaterialIcon { Kind = Material.Icons.MaterialIconKind.Close, Width = 14, Height = 14, Foreground = ThemeBrush("MutedTextBrush") },
                };
                ToolTip.SetTip(close, Loc.T("VEditor_RestoreCutTip"));
                close.Click += (_, _) => _plan.RemoveCut(index);
                var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4 };
                row.Children.Add(new TextBlock
                {
                    Text = $"{VideoCutPlan.Format(s)} – {VideoCutPlan.Format(e)}", FontSize = 12, FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Classes = { "MonoTime" },
                });
                row.Children.Add(close);
                CutChips.Children.Add(new Border
                {
                    Child = row, Background = ThemeBrush("PanelBrush"), BorderBrush = ThemeBrush("DangerBrush"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 2, 4, 2), Margin = new Thickness(0, 2, 6, 2),
                });
            }

            TxtResultSummary.Inlines = new InlineCollection
            {
                new Run(Loc.T("VEditor_NewVideo") + " ") { Foreground = ThemeBrush("MutedTextBrush") },
                new Run(VideoCutPlan.Format(_plan.ResultDurationMs)[..5]) { FontWeight = FontWeight.Bold },
                new Run(" " + Loc.F("VEditor_Instead", VideoCutPlan.Format(_plan.DurationMs)[..5])) { Foreground = ThemeBrush("MutedTextBrush") },
            };
        }

        /// <summary>«Переглянути»: з початку, вирізане пропускається (див. Timer_Tick).</summary>
        private void BtnPreviewCuts_Click(object? sender, RoutedEventArgs e)
        {
            if (!_isVideoLoaded || _mediaPlayer == null) return;
            EnsurePlayerReadyForPlayback();
            double start = _plan.KeptSegments().FirstOrDefault().Start;
            _mediaPlayer.Time = (long)start;
            _mediaPlayer.Play();
            MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Pause;
        }

        private async void BtnApplyCuts_Click(object? sender, RoutedEventArgs e) => await ApplyCutsAsync();

        /// <summary>
        /// «Застосувати»: усі вирізки — одним проходом ffmpeg (залишені шматки склеюються concat), файл замінюється,
        /// відео перезавантажується вже обрізаним, чернетка — чиста. true — застосовано.
        /// </summary>
        private async Task<bool> ApplyCutsAsync()
        {
            if (!_plan.HasCuts || _isApplying || _mediaPlayer == null) return false;
            if (!await GifExport.EnsureAvailableAsync(this)) return false;
            _isApplying = true;
            SetBusy(true);
            ShowToast(Loc.T("VEditor_Cutting"));

            var kept = _plan.KeptSegments();
            double resultMs = Math.Max(1, _plan.ResultDurationMs);
            ShowProgress(Loc.T("VEditor_Cutting"));
            string directory = Path.GetDirectoryName(_sourceFile) ?? "";
            string outputPath = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(_sourceFile)}_cut_{DateTime.Now:HHmmssfff}{Path.GetExtension(_sourceFile)}");

            // Від'єднуємо відео від плеєра, щоб VLC відпустив файл
            _timer?.Stop();
            _isVideoLoaded = false;
            try
            {
                if (_mediaPlayer.IsPlaying) _mediaPlayer.Stop();
                var oldMedia = _mediaPlayer.Media;
                _mediaPlayer.Media = null;
                oldMedia?.Dispose();
            }
            catch (Exception exDetach) { AppLog.Write($"VLC detach error: {exDetach.Message}"); }
            await Task.Delay(150);

            try
            {
                await Task.Run(async () =>
                {
                    // ffmpeg вбудований у програму (Windows — ffmpeg.exe поруч, Mac — усередині .app)
                    string ffmpeg = GifExport.FindFfmpeg() ?? throw new FileNotFoundException(Loc.T("Ffmpeg_MissingTitle"));
                    bool hasAudio = await HasAudioAsync(ffmpeg, _sourceFile);
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpeg,
                        Arguments = VideoCutPlan.BuildFfmpegArgs(_sourceFile, outputPath, kept, hasAudio),
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                    };
                    AppLog.Write($"[Video] вирізки: {_plan.Cuts.Count}, шматків лишається {kept.Count}, звук {hasAudio}");
                    var sw = Stopwatch.StartNew();
                    using (var process = Process.Start(psi))
                    {
                        var errTask = process != null ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
                        // Відсоток поверх відео: «out_time=00:00:12.345678» від -progress
                        int lastPercent = -1;
                        while (process != null && await process.StandardOutput.ReadLineAsync() is string line)
                        {
                            if (!line.StartsWith("out_time=", StringComparison.Ordinal) || !TimeSpan.TryParse(line[9..], System.Globalization.CultureInfo.InvariantCulture, out var done)) continue;
                            int percent = (int)Math.Clamp(done.TotalMilliseconds / resultMs * 100, 0, 99);
                            if (percent == lastPercent) continue;
                            lastPercent = percent;
                            Dispatcher.UIThread.Post(() => ShowProgress(Loc.F("VEditor_CuttingProgress", percent)));
                        }
                        string err = await errTask;
                        if (process != null) await process.WaitForExitAsync();
                        AppLog.Write($"[Video] ffmpeg: {sw.ElapsedMilliseconds} мс, код {process?.ExitCode}");
                        if (process == null || process.ExitCode != 0)
                        {
                            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch (Exception logEx) { AppLog.Warn(logEx); }
                            throw new InvalidOperationException($"FFmpeg повернув помилку {process?.ExitCode}: {err[Math.Max(0, err.Length - 600)..]}");
                        }
                    }

                    // Заміна файла з повторами (VLC може ще кілька мс тримати його)
                    bool replaced = false;
                    for (int retry = 0; retry < 10; retry++)
                    {
                        try
                        {
                            if (File.Exists(_sourceFile)) File.Delete(_sourceFile);
                            File.Move(outputPath, _sourceFile);
                            replaced = true;
                            break;
                        }
                        catch (IOException) when (retry < 9)
                        {
                            await Task.Delay(150);
                        }
                    }
                    if (!replaced) throw new IOException(Loc.T("VEditor_FileLocked"));
                });

                await ReloadVideoAsync();
                _isVideoKept = true; // обрізаний запис користувач явно лишає
                ShowToast(Loc.T("VEditor_CutsApplied"));
                return true;
            }
            catch (Exception ex)
            {
                await ShowErrorDialog(Loc.T("VEditor_ErrSaveTrim"), ex);
                try { await ReloadVideoAsync(keepPlan: true); } catch (Exception logEx) { AppLog.Warn(logEx); }
                return false;
            }
            finally
            {
                _isApplying = false;
                SetBusy(false);
                OnPlanChanged(); // підсумок замість відсотка
            }
        }

        private static async Task<bool> HasAudioAsync(string ffmpeg, string file)
        {
            try
            {
                var probe = new ProcessStartInfo { FileName = ffmpeg, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                probe.ArgumentList.Add("-i");
                probe.ArgumentList.Add(file);
                using var p = Process.Start(probe);
                if (p == null) return false;
                string output = await p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();
                return output.Contains("Audio:", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                AppLog.Write($"Audio probe failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>Відкрити файл у плеєрі заново (після «Застосувати» або помилки).</summary>
        private async Task ReloadVideoAsync(bool keepPlan = false)
        {
            if (_libVLC == null || _mediaPlayer == null || !File.Exists(_sourceFile)) return;
            if (VideoPlayer.MediaPlayer == null) VideoPlayer.MediaPlayer = _mediaPlayer;
            VlcShared.ReplaceMedia(_mediaPlayer, new LibVLCSharp.Shared.Media(_libVLC, _sourceFile, FromType.FromPath));
            _mediaPlayer.Play();
            for (int i = 0; i < 25 && (_mediaPlayer.Length <= 0 || !_mediaPlayer.IsPlaying); i++) await Task.Delay(50);
            await Task.Delay(150);
            _mediaPlayer.Pause();
            _mediaPlayer.Time = 0;
            MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
            _isVideoLoaded = true;
            if (!keepPlan) ResetPlanForLoadedVideo();
            TxtCurrentTime.Text = "00:00.00";
            Timeline.PositionMs = 0;
            _timer?.Start();
        }

        /// <summary>
        /// Відсоток «Застосувати» — у нижній панелі: поверх відео його не видно (VLC малює в окремому системному вікні,
        /// яке перекриває все, що малює програма; так само ховалися й підказки-тости).
        /// </summary>
        private void ShowProgress(string text)
        {
            CutsPanel.IsVisible = true;
            TxtResultSummary.Inlines = new InlineCollection { new Run(text) { FontWeight = FontWeight.Bold, Foreground = ThemeBrush("AccentBrush") } };
        }

        private void SetBusy(bool busy)
        {
            foreach (var b in new Control[] { BtnDone, BtnUpload, BtnGif, BtnApplyCuts, BtnPreviewCuts, BtnCutSelection, BtnTrimEdges, BtnConfirmMode, BtnSetStartHere, BtnSetEndHere })
                b.IsEnabled = !busy;
            BtnUndoCut.IsEnabled = !busy && _plan.CanUndo;
        }

        /// <summary>
        /// Є незастосовані вирізки, а користувач іде далі (Google Диск, GIF): «Так» — застосувати, «Ні» — без них.
        /// false — скасовано (або застосувати не вдалось).
        /// </summary>
        private async Task<bool> ResolvePendingCutsAsync()
        {
            if (!_plan.HasCuts) return true;
            var box = MessageBoxManager.GetMessageBoxStandard(Loc.T("VEditor_PendingTitle"), Loc.F("VEditor_PendingExport", _plan.Cuts.Count),
                MsBox.Avalonia.Enums.ButtonEnum.YesNoCancel, MsBox.Avalonia.Enums.Icon.Question);
            var answer = await box.ShowWindowDialogAsync(this);
            if (answer == MsBox.Avalonia.Enums.ButtonResult.Yes) return await ApplyCutsAsync();
            return answer == MsBox.Avalonia.Enums.ButtonResult.No;
        }

        private async Task AskPendingCutsBeforeCloseAsync()
        {
            var box = MessageBoxManager.GetMessageBoxStandard(Loc.T("VEditor_PendingTitle"), Loc.F("VEditor_PendingClose", _plan.Cuts.Count),
                MsBox.Avalonia.Enums.ButtonEnum.YesNoCancel, MsBox.Avalonia.Enums.Icon.Question);
            var answer = await box.ShowWindowDialogAsync(this);
            if (answer == MsBox.Avalonia.Enums.ButtonResult.Cancel || answer == MsBox.Avalonia.Enums.ButtonResult.None) return;
            if (answer == MsBox.Avalonia.Enums.ButtonResult.Yes && !await ApplyCutsAsync()) return;
            _cutsDecided = true;
            Close();
        }

        /// <summary>«Готово»: залишити відео й закрити редактор (незастосовані вирізки — спершу питання в Closing).</summary>
        private void BtnDone_Click(object? sender, RoutedEventArgs e)
        {
            _isVideoKept = true;
            if (!_plan.HasCuts) ShowToast(Loc.T("VEditor_VideoSaved"));
            Close();
        }

        private void OnEditorKeyDown(object? sender, KeyEventArgs e)
        {
            if (!_isVideoLoaded) return;
            bool primary = OperatingSystem.IsMacOS() ? e.KeyModifiers.HasFlag(KeyModifiers.Meta) : e.KeyModifiers.HasFlag(KeyModifiers.Control);
            switch (e.Key)
            {
                case Key.Space when e.KeyModifiers == KeyModifiers.None: BtnPlayPause_Click(this, new RoutedEventArgs()); break;
                case Key.I when e.KeyModifiers == KeyModifiers.None: BtnSetStartHere_Click(this, new RoutedEventArgs()); break;
                case Key.O when e.KeyModifiers == KeyModifiers.None: BtnSetEndHere_Click(this, new RoutedEventArgs()); break;
                case Key.Delete or Key.Back when e.KeyModifiers == KeyModifiers.None: BtnCutSelection_Click(this, new RoutedEventArgs()); break;
                case Key.Enter when _mode != CutTimelineMode.None: ConfirmMode(); break;
                case Key.Escape when _mode != CutTimelineMode.None: SetMode(CutTimelineMode.None); break;
                case Key.Left when e.KeyModifiers == KeyModifiers.None: BtnRewind5_Click(this, new RoutedEventArgs()); break;
                case Key.Right when e.KeyModifiers == KeyModifiers.None: BtnForward5_Click(this, new RoutedEventArgs()); break;
                case Key.Z when primary: _plan.Undo(); break;
                default: return;
            }
            e.Handled = true;
        }

        // ---- Для самоперевірки в CI ----

        /// <summary>Виділити фрагмент у відсотках тривалості.</summary>
        internal void SelfTestSelect(double startPercent, double endPercent)
        {
            Timeline.SelectionStartMs = Timeline.DurationMs * startPercent / 100.0;
            Timeline.SelectionEndMs = Timeline.DurationMs * endPercent / 100.0;
            SetMode(CutTimelineMode.Cut);
        }

        internal int CutCount => _plan.Cuts.Count;
        /// <summary>У режимі вирізання й фрагмент є на шкалі.</summary>
        internal bool InCutModeWithSelection => _mode == CutTimelineMode.Cut && Timeline.HasSelection;
        internal string ResultSummaryText => string.Concat(TxtResultSummary.Inlines?.OfType<Run>().Select(r => r.Text) ?? Array.Empty<string>());
        internal bool IsApplying => _isApplying;

        /// <summary>Відкинути незастосовані вирізки (без питань).</summary>
        internal void DiscardCuts() { _plan.Reset(_plan.DurationMs); SetMode(CutTimelineMode.None); }

        private async void BtnUpload_Click(object? sender, RoutedEventArgs e)
        {
            if (!await UploadConsent.ConfirmAsync(this)) return;
            if (!await ResolvePendingCutsAsync()) return;
            _isVideoKept = true;

            BtnDone.IsEnabled = false;
            BtnUpload.IsEnabled = false;

            ShowToast(Loc.T("VEditor_PreparingUpload"));

            // Лише пауза: раніше плеєр тут повністю звільнявся, і якщо завантаження не вдалось — редактор лишався без відео
            try
            {
                if (_mediaPlayer?.IsPlaying == true) _mediaPlayer.Pause();
                MainPlayIcon.Kind = Material.Icons.MaterialIconKind.Play;
            }
            catch (Exception ex) { AppLog.Warn(ex); }

            ShowToast(Loc.T("VEditor_UploadingDrive"));
            try
            {
                string link = await GoogleDriveManager.UploadVideoAsync(_sourceFile);

                if (!string.IsNullOrEmpty(link))
                {
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard != null) await clipboard.SetTextAsync(link);
                    ShowToast(Loc.T("VEditor_LinkCopied"));

                    await Task.Delay(1000);
                    this.Close();
                }
                else
                {
                    ShowToast(Loc.T("VEditor_EmptyLink"));
                    BtnDone.IsEnabled = true;
                    BtnUpload.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                await ShowErrorDialog(Loc.T("VEditor_ErrDrive"), ex);
                ShowToast(Loc.T("VEditor_UploadError"));
                BtnDone.IsEnabled = true;
                BtnUpload.IsEnabled = true;
            }
        }

        /// <summary>Експорт поточного відео в GIF (2.9.0): вибір файлу → ffmpeg з власною палітрою.</summary>
        private async void BtnGif_Click(object? sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_sourceFile) || !File.Exists(_sourceFile)) return;
            if (!await GifExport.EnsureAvailableAsync(this)) return;
            if (!await ResolvePendingCutsAsync()) return;
            try
            {
                var options = new Avalonia.Platform.Storage.FilePickerSaveOptions
                {
                    Title = Loc.T("VEditor_GifTip"),
                    SuggestedFileName = Path.GetFileNameWithoutExtension(_sourceFile) + ".gif",
                    DefaultExtension = "gif",
                    FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("GIF") { Patterns = new[] { "*.gif" }, MimeTypes = new[] { "image/gif" } } },
                    ShowOverwritePrompt = true
                };
                try
                {
                    Directory.CreateDirectory(ImageExport.SaveFolder);
                    var start = await StorageProvider.TryGetFolderFromPathAsync(ImageExport.SaveFolder);
                    if (start != null) options.SuggestedStartLocation = start;
                }
                catch (Exception ex) { AppLog.Warn(ex); }

                var file = await StorageProvider.SaveFilePickerAsync(options);
                string? path = file?.TryGetLocalPath();
                if (string.IsNullOrEmpty(path)) return;

                BtnGif.IsEnabled = false;
                ShowToast(Loc.T("VEditor_GifCreating"));
                await GifExport.ExportAsync(_sourceFile, path);
                ShowToast(Loc.F("Editor_Saved", Path.GetFileName(path)));
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "Експорт GIF");
                await MessageBoxManager.GetMessageBoxStandard(Loc.T("Common_Error"), Loc.F("VEditor_GifFailed", ex.Message)).ShowWindowDialogAsync(this);
            }
            finally
            {
                BtnGif.IsEnabled = true;
            }
        }

        private void ShowToast(string message)
        {
            ToastText.Text = message;
            ToastNotification.IsVisible = true;
            DispatcherTimer.RunOnce(() =>
            {
                if (ToastNotification != null) ToastNotification.IsVisible = false;
            }, TimeSpan.FromSeconds(3));
        }

        private void ReturnToHistoryIfNeeded()
        {
            if (_returnedToHistory) return;
            _returnedToHistory = true;
            _historyOwner?.ReturnFromEditor(_sourceHistoryItem, isVideo: true);
        }

        private void BtnBackToHistory_Click(object? sender, RoutedEventArgs e)
        {
            CleanUpVlcBackground();
            this.Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            CleanUpVlcBackground();
            ReturnToHistoryIfNeeded();

            if (!string.IsNullOrEmpty(_backupOriginalFile))
            {
                try { if (File.Exists(_backupOriginalFile)) File.Delete(_backupOriginalFile); }
                catch (Exception logEx) { AppLog.Warn(logEx); }
            }

            if (_isNewRecording && !_isVideoKept)
            {
                string pathToDelete = _sourceFile;
                Task.Run(async () =>
                {
                    await Task.Delay(500);
                    try { if (File.Exists(pathToDelete)) File.Delete(pathToDelete); }
                    catch (Exception ex) { AppLog.Write($"Не вдалося видалити тимчасове відео: {ex.Message}"); }
                });
            }
        }
    }
}
