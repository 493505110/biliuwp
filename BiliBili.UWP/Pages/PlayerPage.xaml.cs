using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Graphics.Display;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System.Display;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.Popups;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;
using Windows.Media.Core;
using Newtonsoft.Json.Linq;
using Windows.Media.Editing;
using BiliBili.UWP.Helper;
using NSDanmaku.Helper;
using BiliBili.UWP.Controls;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using System.Diagnostics;
using BiliBili.UWP.Modules;
using BiliBili.UWP.Modules.Detail;
using BiliBili.UWP.Modules.Playback;
using BiliBili.UWP.Pages.User;
using BiliBili.UWP.Api;
using Windows.Media.Streaming.Adaptive;
using Windows.Media.MediaProperties;
using System.Numerics;
using BiliBili.UWP.Models;

// “空白页”项模板在 http://go.microsoft.com/fwlink/?LinkId=234238 上有介绍

namespace BiliBili.UWP.Pages
{
    public enum PlayMode
    {
        Bangumi,
        Movie,
        VipBangumi,
        Video,
        QQ,
        Sohu,
        Local,
        FormLocal
    }
    enum HeartBeatType
    {
        Start,
        Play,
        End
    }
    /// <summary>
    /// 可用于自身或导航至 Frame 内部的空白页。
    /// </summary>
    public sealed partial class PlayerPage : Page
    {
        MediaPlayer mediaPlayer;
        MediaPlayer mediaPlayer_audio;
        FFmpegDashSource ffmpegDashSource;
        PlaybackNetworkMonitor playbackNetworkMonitor;
        readonly DispatcherTimer playbackNetworkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        PlayerAPI playerAPI;
        readonly PlaybackRequestGate playbackRequestGate = new PlaybackRequestGate();
        CancellationTokenSource danmakuLoadCancellation;
        int pendingPlaybackRequest;
        PlaybackRestoreState pendingPlaybackRestoreState;
        int subtitleLoadVersion;
        int biliJumpLoadVersion;
        int interactiveDanmakuLoadVersion;
        double lastBasDanmakuPosition = -1;
        DateTime lastBasDanmakuPositionAt;
        double basDanmakuWindowStart = -1;
        double basDanmakuWindowEnd = -1;
        List<ScriptDanmakuModel> scriptDanmuPool = new List<ScriptDanmakuModel>();
        double lastScriptDanmakuPosition = -1;
        DateTime lastScriptDanmakuPositionAt;
        readonly ScriptDanmakuSeekState scriptDanmakuSeekState = new ScriptDanmakuSeekState();
        // 手动加载的脚本（菜单「加载代码弹幕」）与当前视频下发的 mode=8 代码弹幕
        // 是两个独立来源，各自记账、合并成 scriptDanmuPool 后再推给宿主。
        // 分开存的原因：① 视频下发的池会随分页加载反复落定，不能冲掉手动加载的脚本；
        // ② 换集 / 清除时要能分辨清哪个来源。
        List<ScriptDanmakuModel> manualScriptDanmakuPool = new List<ScriptDanmakuModel>();
        List<ScriptDanmakuModel> scriptDanmakuPoolFromVideo = new List<ScriptDanmakuModel>();
        int videoScriptDanmakuCount;
        readonly ScriptDanmakuDiagnostics scriptDanmakuDiagnostics = new ScriptDanmakuDiagnostics();
        List<BiliJumpAdSegment> biliJumpAds = new List<BiliJumpAdSegment>();
        BiliJumpAdSegment biliJumpCurrentAd;
        string biliJumpLastNotifiedKey;
        string biliJumpLastHandledKey;
        private const double BiliJumpMinimumDurationSeconds = 150;
        private const double BasDanmakuLookbackSeconds = 45;
        private const double BasDanmakuLookaheadSeconds = 70;
        private const double BasDanmakuWindowRefreshThresholdSeconds = 25;
        /// <summary>
        /// 这一下点击是否落在了播放控制栏上（由 MTC_Tapped_1 登记）。
        /// 控制栏的 Tapped 先于 playerSurface 触发，需要等 BAS 弹幕判定完是否命中互动元素，
        /// 才能决定要不要切换控制栏显隐
        /// </summary>
        bool mtcTapPendingToggle;
        bool isPlaybackLocked;
        bool isPlaybackLockAvailable;
        readonly DispatcherTimer playbackUnlockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        bool _isExiting = false;//退出页面标志,防止3秒延迟后仍播放下一集
        public PlayerPage()
        {
            this.InitializeComponent();
            this.NavigationCacheMode = NavigationCacheMode.Disabled;
            InitializePlaybackLock();
            InitMediaPlayer();
            danmakuParse = new DanmakuParse();
            playerAPI = new PlayerAPI();
            MTC.DanmuLoaded += MTC_DanmuLoaded;
            playerSurface.AddHandler(
                UIElement.TappedEvent,
                new TappedEventHandler(PlayerSurface_Tapped),
                true);
            // 子控件可能已经处理事件；仍监听播放器区域，但排除实际的控制栏按钮。
            playerSurface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(PlayerSurface_PointerMoved), true);
            playerSurface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PlayerSurface_PointerPressed), true);
            playerSurface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PlayerSurface_PointerReleased), true);
            playerSurface.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(PlayerSurface_PointerExited), true);
            playerSurface.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PlayerSurface_PointerCanceled), true);
            playerSurface.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PlayerSurface_PointerCanceled), true);
        }

        private void InitializePlaybackLock()
        {
#if DEBUG
            isPlaybackLockAvailable = true;
#else
            try
            {
                isPlaybackLockAvailable = new Windows.Devices.Input.TouchCapabilities().TouchPresent > 0;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("检测播放锁定按钮的设备支持失败", LogType.ERROR, ex);
            }
#endif
            MTC.ControlPanelVisibilityChanged += MTC_ControlPanelVisibilityChanged;
            playbackUnlockTimer.Tick += PlaybackUnlockTimer_Tick;
            Unloaded += (sender, args) => playbackUnlockTimer.Stop();
            UpdatePlaybackLockVisibility();
        }

        private void MTC_ControlPanelVisibilityChanged(object sender, bool visible)
        {
            UpdatePlaybackLockVisibility();
        }

        private void UpdatePlaybackLockVisibility()
        {
            if (_isExiting || !isPlaybackLockAvailable)
            {
                btn_PlaybackLock.Visibility = Visibility.Collapsed;
            }
            else if (!isPlaybackLocked)
            {
                btn_PlaybackLock.Visibility = MTC.IsControlPanelVisible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void ShowPlaybackUnlockButton()
        {
            if (_isExiting || !isPlaybackLocked || !isPlaybackLockAvailable) return;
            btn_PlaybackLock.Visibility = Visibility.Visible;
            playbackUnlockTimer.Stop();
            playbackUnlockTimer.Start();
        }

        private void PlaybackUnlockTimer_Tick(object sender, object e)
        {
            playbackUnlockTimer.Stop();
            if (!isPlaybackLocked) return;
            // 隐藏前移走按钮焦点，避免键盘/辅助功能焦点留在不可见元素上。
            if (btn_PlaybackLock.FocusState != FocusState.Unfocused)
            {
                sp_View.Focus(FocusState.Programmatic);
            }
            btn_PlaybackLock.Visibility = Visibility.Collapsed;
        }

        private void PlaybackLock_Click(object sender, RoutedEventArgs e)
        {
            SetPlaybackLocked(!isPlaybackLocked);
        }

        private void SetPlaybackLocked(bool locked)
        {
            playbackUnlockTimer.Stop();
            isPlaybackLocked = locked;
            mtcTapPendingToggle = false;
            ssValue = 0;
            ssPositionShadow.Visibility = Visibility.Collapsed;
            if (locked)
            {
                sp_View.IsPaneOpen = false;
                scriptDanmakuControl?.PushPointerEvent("cancel", 0, 0, 0, false);
            }
            MTC.SetInteractionLocked(locked);
            playbackLockShield.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            playbackLockIcon.Glyph = locked ? "\uE72E" : "\uE785";
            var label = locked ? "解锁播放操作" : "锁定播放操作";
            btn_PlaybackLock.Label = label;
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(btn_PlaybackLock, label);
            ToolTipService.SetToolTip(btn_PlaybackLock, label);
            UpdatePlaybackLockVisibility();
            if (locked)
            {
                ShowPlaybackUnlockButton();
            }
            if (!_isExiting)
            {
                // 将焦点从刚隐藏的控制栏移走，保留键盘/辅助功能的解锁入口。
                btn_PlaybackLock.Focus(FocusState.Programmatic);
            }
        }

        private void PlaybackLockShield_Tapped(object sender, TappedRoutedEventArgs e)
        {
            ShowPlaybackUnlockButton();
            e.Handled = true;
        }
        private void PlaybackLockShield_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => e.Handled = true;
        private void PlaybackLockShield_RightTapped(object sender, RightTappedRoutedEventArgs e) => e.Handled = true;

        private void InitMediaPlayer()
        {
            mediaPlayer = new MediaPlayer();
            mediaPlayer.PlaybackSession.PositionChanged += PlaybackSession_PositionChanged;
            mediaPlayer.PlaybackSession.NaturalVideoSizeChanged += PlaybackSession_NaturalVideoSizeChanged;
            mediaPlayer.MediaOpened += MediaPlayer_MediaOpened;
            mediaPlayer.VolumeChanged += MediaPlayer_VolumeChanged;
            mediaPlayer.PlaybackSession.BufferingProgressChanged += PlaybackSession_BufferingProgressChanged;
            mediaPlayer.MediaEnded += MediaPlayer_MediaEnded;
            mediaPlayer.MediaFailed += MediaPlayer_MediaFailed;
            mediaPlayer.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
            mediaElement.SetMediaPlayer(mediaPlayer);
        }

        private void DetachMediaPlayerEvents(MediaPlayer player)
        {
            if (player == null)
            {
                return;
            }

            player.PlaybackSession.PositionChanged -= PlaybackSession_PositionChanged;
            player.PlaybackSession.NaturalVideoSizeChanged -= PlaybackSession_NaturalVideoSizeChanged;
            player.MediaOpened -= MediaPlayer_MediaOpened;
            player.VolumeChanged -= MediaPlayer_VolumeChanged;
            player.PlaybackSession.BufferingProgressChanged -= PlaybackSession_BufferingProgressChanged;
            player.MediaEnded -= MediaPlayer_MediaEnded;
            player.MediaFailed -= MediaPlayer_MediaFailed;
            player.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
        }

        private void DisposeAuxiliaryMediaPlayer()
        {
            var player = mediaPlayer_audio;
            mediaPlayer_audio = null;
            if (player == null)
            {
                return;
            }

            try
            {
                player.Pause();
                player.Source = null;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("释放辅助音频播放器失败", LogType.ERROR, ex);
            }
            finally
            {
                try
                {
                    player.Dispose();
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLog("销毁辅助音频播放器失败", LogType.ERROR, ex);
                }
            }
        }

        private void DisposeMediaPlayer(bool releaseSystemMediaControls)
        {
            ReleasePlaybackNetworkMonitor();
            ffmpegDashSource?.CancelPendingReads();
            var player = mediaPlayer;
            mediaPlayer = null;
            DisposeAuxiliaryMediaPlayer();
            if (player != null)
            {
                try
                {
                    DetachMediaPlayerEvents(player);
                    player.Pause();
                    if (releaseSystemMediaControls)
                    {
                        ReleaseSystemMediaTransportControls(player);
                    }
                    player.Source = null;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLog("释放视频播放器失败", LogType.ERROR, ex);
                }
                finally
                {
                    ReleaseFFmpegDashSource();
                    try
                    {
                        mediaElement.SetMediaPlayer(null);
                        player.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLog("销毁视频播放器失败", LogType.ERROR, ex);
                    }
                }
            }
            else
            {
                ReleaseFFmpegDashSource();
            }
        }

        /// <summary>重置 MediaPlayer:MediaFailed 后同一实例无法通过重设 Source 恢复,必须重建实例。</summary>
        private void ResetMediaPlayer()
        {
            try
            {
                var volume = mediaPlayer?.Volume ?? SettingHelper.Get_Volume();
                DisposeMediaPlayer(true);
                InitMediaPlayer();
                SetVolume(volume);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("重建视频播放器失败", LogType.ERROR, ex);
            }
        }

        private void MediaPlayer_VolumeChanged(MediaPlayer sender, object args)
        {
            if (!ReferenceEquals(sender, mediaPlayer))
            {
                return;
            }

            var audioPlayer = mediaPlayer_audio;
            if (audioPlayer == null)
            {
                return;
            }

            try
            {
                audioPlayer.Volume = sender.Volume;
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(audioPlayer, mediaPlayer_audio))
                {
                    LogHelper.WriteLog("同步辅助音频音量失败", LogType.ERROR, ex);
                }
            }
        }

        private void PlaybackSession_PositionChanged(MediaPlaybackSession sender, object args)
        {
            if (mediaPlayer == null || !ReferenceEquals(sender, mediaPlayer.PlaybackSession))
            {
                return;
            }

            try
            {
                if (Dispatcher.HasThreadAccess)
                {
                    HandleBiliJumpPosition();
                    HandleInteractiveDanmakuPosition();
                    SyncBasDanmakuPosition();
                    SyncScriptDanmakuPosition();
                    SyncPositionDanmakuPlayback();
                }
                else
                {
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        try
                        {
                            if (mediaPlayer != null && ReferenceEquals(sender, mediaPlayer.PlaybackSession))
                            {
                                HandleBiliJumpPosition();
                                HandleInteractiveDanmakuPosition();
                                SyncBasDanmakuPosition();
                                SyncScriptDanmakuPosition();
                                SyncPositionDanmakuPlayback();
                            }
                        }
                        catch (Exception ex)
                        {
                            LogHelper.WriteLog("处理 BiliJump AI 播放位置失败", LogType.ERROR, ex);
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("处理 BiliJump AI 播放位置失败", LogType.ERROR, ex);
            }

            var audioPlayer = mediaPlayer_audio;
            if (audioPlayer == null)
            {
                return;
            }

            try
            {
                var audioSession = audioPlayer.PlaybackSession;
                var position = sender.Position;
                if (Math.Abs(position.TotalSeconds - audioSession.Position.TotalSeconds) > 1)
                {
                    audioSession.Position = position;
                }
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(audioPlayer, mediaPlayer_audio))
                {
                    LogHelper.WriteLog("同步辅助音频位置失败", LogType.ERROR, ex);
                }
            }
        }

        private async void PlaybackSession_NaturalVideoSizeChanged(MediaPlaybackSession sender, object args)
        {
            if (mediaPlayer == null || !ReferenceEquals(sender, mediaPlayer.PlaybackSession))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (mediaPlayer == null
                    || !ReferenceEquals(sender, mediaPlayer.PlaybackSession)
                    || !playbackRequestGate.IsCurrent(callbackRequest))
                {
                    return;
                }

                txt_VideoWidth.Text = sender.NaturalVideoWidth.ToString();
                txt_VideoHeight.Text = sender.NaturalVideoHeight.ToString();
            });
        }




        #region MediaPlayer事件
        private async void MediaPlayer_MediaOpened(MediaPlayer sender, object args)
        {
            if (!ReferenceEquals(sender, mediaPlayer))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {

                try
                {
                    if (!ReferenceEquals(sender, mediaPlayer) || !playbackRequestGate.IsCurrent(callbackRequest))
                    {
                        return;
                    }

                    SetSystemMediaTransportControl();
                    MTC_Video360Changed(this, MTC.Video360);
                    if (pendingPlaybackRestoreState != null && playbackRequestGate.IsCurrent(pendingPlaybackRequest))
                    {
                        var restoreState = pendingPlaybackRestoreState;
                        pendingPlaybackRestoreState = null;
                        sender.PlaybackSession.Position = PlaybackPosition.Clamp(restoreState.Position, sender.PlaybackSession.NaturalDuration);
                        if (restoreState.ShouldPlay)
                        {
                            sender.Play();
                        }
                        else
                        {
                            sender.Pause();
                        }
                        return;
                    }
                    var record = SqlHelper.GetVideoWatchRecord(string.IsNullOrEmpty(playNow.episode_id) ? playNow.Mid : "ep" + playNow.episode_id);
                    if (record != null && record.Post != 0)
                    {
                        if (SettingHelper.Get_SkipToHistory())
                        {
                            var session = sender.PlaybackSession;
                            session.Position = PlaybackPosition.Clamp(TimeSpan.FromSeconds(record.Post), session.NaturalDuration);
                        }
                        else
                        {
                            TimeSpan ts = new TimeSpan(0, 0, record.Post);
                            LastPost = record.Post;
                            btn_ViewPost.Content = "上次播放到" + ts.Hours.ToString("00") + ":" + ts.Minutes.ToString("00") + ":" + ts.Seconds.ToString("00");
                            btn_ViewPost.Visibility = Visibility.Visible;
                            await Task.Delay(5000);
                            if (!ReferenceEquals(sender, mediaPlayer)
                                || !playbackRequestGate.IsCurrent(callbackRequest))
                            {
                                return;
                            }
                            btn_ViewPost.Visibility = Visibility.Collapsed;
                        }
                    }


                }
                catch (Exception)
                {

                }
            });
        }
        private async void PlaybackSession_PlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            if (mediaPlayer == null || !ReferenceEquals(sender, mediaPlayer.PlaybackSession))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (mediaPlayer == null
                    || !ReferenceEquals(sender, mediaPlayer.PlaybackSession)
                    || !playbackRequestGate.IsCurrent(callbackRequest))
                {
                    return;
                }

                switch (sender.PlaybackState)
                {
                    //case  MediaPlaybackState.Closed:
                    //    if (_systemMediaTransportControls != null)
                    //    {
                    //        _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Closed;
                    //    }


                    //    break;
                    case MediaPlaybackState.Opening:

                        progress.Visibility = Visibility.Visible;

                        break;
                    case MediaPlaybackState.Buffering:
                        progress.Visibility = Visibility.Visible;
                        mediaPlayer_audio?.Pause();
                        danmu?.PauseDanmaku();
                        break;
                    case MediaPlaybackState.Playing:
                        mediaPlayer.PlaybackSession.PlaybackRate = slider_Rate.Value;
                        if (mediaPlayer_audio != null)
                        {
                            mediaPlayer_audio.PlaybackSession.PlaybackRate = mediaPlayer.PlaybackSession.PlaybackRate;
                            mediaPlayer_audio.Play();
                        }
                        progress.Visibility = Visibility.Collapsed;
                        danmu?.ResumeDanmaku();

                        if (timer != null)
                        {
                            timer.Start();
                        }

                        break;
                    case MediaPlaybackState.Paused:
                        progress.Visibility = Visibility.Collapsed;
                        danmu?.PauseDanmaku();
                        if (timer != null)
                        {
                            timer.Stop();
                        }
                        mediaPlayer_audio?.Pause();
                        break;
                    //case MediaPlaybackState.Stopped:
                    //    if (_systemMediaTransportControls != null)
                    //    {
                    //        _systemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Stopped;
                    //    }

                    //    progress.Visibility = Visibility.Collapsed;
                    //    danmu.ClearAll();
                    //    if (timer != null)
                    //    {
                    //        timer.Stop();
                    //    }

                    //    break;
                    default:
                        break;
                }

                SyncBasDanmakuPlaybackState();
                SyncScriptDanmakuPlaybackState();
                SyncPositionDanmakuPlayback();
            });

        }

        private void PlayerPage_VisibilityChanged(object sender, VisibilityChangedEventArgs e)
        {
            if (!e.Visible) scriptDanmakuControl?.PushPointerEvent("cancel", 0, 0, 0, false);
            // 窗口从最小化还原时,XAML 会一并恢复此前被 Pause 的 Storyboard,
            // 暂停/缓冲状态下的弹幕会自己滚动起来,这里按当前播放状态重新对齐。
            if (mediaPlayer?.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing)
            {
                return;
            }

            danmu?.PauseDanmaku();
        }

        private async void PlaybackSession_BufferingProgressChanged(MediaPlaybackSession sender, object args)
        {
            if (mediaPlayer == null || !ReferenceEquals(sender, mediaPlayer.PlaybackSession))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (mediaPlayer == null
                    || !ReferenceEquals(sender, mediaPlayer.PlaybackSession)
                    || !playbackRequestGate.IsCurrent(callbackRequest))
                {
                    return;
                }

                var progressText = sender.BufferingProgress.ToString("P");
                pr.Text = progressText;
                txt_BufferingProgress.Text = progressText;
            });
        }
        private async void MediaPlayer_MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            if (!ReferenceEquals(sender, mediaPlayer))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                if (!ReferenceEquals(sender, mediaPlayer) || !playbackRequestGate.IsCurrent(callbackRequest))
                {
                    return;
                }

                await new MessageDialog($"无法播放此视频 ＞﹏＜ \r\n{args.Error.ToString()}: {args.ExtendedErrorCode?.Message ?? "未知错误"}\r\n请尝试更换清晰度或者在播放设置中打开/关闭DASH").ShowAsync();
                // 失败后重建 MediaPlayer,避免同一实例的失败状态污染后续所有播放
                if (ReferenceEquals(sender, mediaPlayer) && playbackRequestGate.IsCurrent(callbackRequest))
                {
                    ResetMediaPlayer();
                }
            });
        }
        private async void MediaPlayer_MediaEnded(MediaPlayer sender, object args)
        {
            if (!ReferenceEquals(sender, mediaPlayer))
            {
                return;
            }

            var callbackRequest = playbackRequestGate.Current;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    if (!ReferenceEquals(sender, mediaPlayer) || !playbackRequestGate.IsCurrent(callbackRequest))
                    {
                        return;
                    }

                    if (cb_setting_1.IsChecked.Value)
                    {
                        var audioPlayer = mediaPlayer_audio;
                        if (audioPlayer != null)
                        {
                            // 重置辅助音频播放器,避免 FFmpeg 双播放器模式下第二轮循环无声或音频停在结束状态
                            audioPlayer.Pause();
                            audioPlayer.PlaybackSession.Position = TimeSpan.Zero;
                            audioPlayer.Play();
                        }
                        mediaElement.MediaPlayer.Play();
                        danmu?.ClearAll();
                        return;
                    }
                    if (gv_play.SelectedIndex == gv_play.Items.Count - 1)
                    {
                        // 播完最后一集：原版 M8 的 ScriptPlayer.completeHandler 会把
                        // Player.state 置成 "stop"（ScriptPlayer.as:212-215），
                        // 这里把停止态推给脚本，让依赖它的脚本能收尾。
                        _ = scriptDanmakuControl?.SetPlaybackStoppedAsync(
                            Math.Max(0, mediaPlayer?.PlaybackSession?.Position.TotalSeconds ?? 0),
                            GetScriptDanmakuPlaybackRate());
                        if (playNow.isInteraction)
                        {
                            if (nodeInfo.edges != null)
                            {
                                if (nodeInfo.edges.choices.Count == 1)
                                {
                                    ChangeNode(nodeInfo.edges.choices[0].node_id, nodeInfo.edges.choices[0].cid.ToString());
                                }
                                else
                                {
                                    gridview_node.Visibility = Visibility.Visible;
                                }
                            }
                            else
                            {
                                Utils.ShowMessageToast("互动视频已结束，可点击右下角选择节点重新开始", 3000);
                            }

                        }
                        else
                        {
                            if (cb_setting_2.IsChecked.Value)
                            {
                                gv_play.SelectedIndex = 0;
                            }
                            else
                            {
                                Utils.ShowMessageToast("全部看完了", 3000);
                                mediaPlayer_audio?.Pause();
                            }
                        }
                    }
                    else
                    {
                        //mediaElement.MediaPlayer.PlaybackSession.();
                        Utils.ShowMessageToast("3秒后播放下一集", 3000);
                        await Task.Delay(3000);
                        //等待期间用户可能已退出播放页,不再继续播放下一集
                        if (_isExiting
                            || !ReferenceEquals(sender, mediaPlayer)
                            || !playbackRequestGate.IsCurrent(callbackRequest))
                        {
                            return;
                        }
                        gv_play.SelectedIndex += 1;
                    }
                }
                catch (Exception)
                {
                }
            });

        }

        #endregion
        private void MTC_DanmuLoaded(object sender, NSDanmaku.Controls.Danmaku e)
        {
            if (e != null)
            {
                danmu = e;
                ApplyDanmakuRenderCompatibilityMode();
                ApplyOrdinaryDanmakuSuppression();
                RefreshPositionDanmakuPool();
            }
        }

        /// <summary>
        /// keyUp 只用于脚本的 <c>Player.keyTrigger(f, timeout, true)</c>；
        /// 播放器自身的行为全部挂在 KeyDown 上，这里不改任何既有逻辑。
        /// </summary>
        private void PlayerPage_KeyUp(CoreWindow sender, KeyEventArgs args)
        {
            if (isPlaybackLocked)
            {
                args.Handled = true;
                return;
            }
            _ = scriptDanmakuControl?.PushKeyEventAsync((int)args.VirtualKey, true,
                mediaPlayer?.PlaybackSession.Position.TotalSeconds);
        }

        private void PlayerPage_KeyDown(CoreWindow sender, KeyEventArgs args)
        {

            args.Handled = true;
            if (isPlaybackLocked)
            {
                if (args.VirtualKey == Windows.System.VirtualKey.Escape)
                {
                    SetPlaybackLocked(false);
                }
                return;
            }
            // 转发给脚本的 Player.keyTrigger（宿主侧只投递 M8 允许的那组键）。
            // 只做监听、不消费：这里的 Handled 语义与脚本无关，保持原样。
            _ = scriptDanmakuControl?.PushKeyEventAsync((int)args.VirtualKey, false,
                mediaPlayer?.PlaybackSession.Position.TotalSeconds);
            if (sp_View.IsPaneOpen)
            {
                return;
            }
            switch (args.VirtualKey)
            {
                case Windows.System.VirtualKey.A:
                    if (MTC.Video360)
                        mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(.05f, 0, 0);
                    break;
                case Windows.System.VirtualKey.S:
                    if (MTC.Video360)
                        mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(0, 0, .05f);
                    break;
                case Windows.System.VirtualKey.W:
                    if (MTC.Video360)
                        mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(0, 0, -.05f);
                    break;
                case Windows.System.VirtualKey.D:
                    if (MTC.Video360)
                        mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(-.05f, 0, 0);
                    break;

                case Windows.System.VirtualKey.Space:
                    if (mediaElement.MediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                    {
                        mediaElement.MediaPlayer.Pause();
                    }
                    else
                    {
                        mediaElement.MediaPlayer.Play();
                    }
                    break;
                case Windows.System.VirtualKey.Left:
                    var backwardSession = mediaElement.MediaPlayer.PlaybackSession;
                    backwardSession.Position = PlaybackPosition.Clamp(
                        backwardSession.Position.Subtract(TimeSpan.FromSeconds(3)),
                        backwardSession.NaturalDuration);
                    Utils.ShowMessageToast(mediaElement.MediaPlayer.PlaybackSession.Position.Hours.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.Position.Minutes.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.Position.Seconds.ToString("00"), 3000);
                    break;
                case Windows.System.VirtualKey.Up:
                    {
                        var volume = mediaElement.MediaPlayer.Volume + 0.1;
                        SetVolume(volume);
                        Utils.ShowMessageToast("音量:" + mediaElement.MediaPlayer.Volume.ToString("P"), 3000);
                    }
                    break;
                case Windows.System.VirtualKey.Right:
                    var forwardSession = mediaElement.MediaPlayer.PlaybackSession;
                    forwardSession.Position = PlaybackPosition.Clamp(
                        forwardSession.Position.Add(TimeSpan.FromSeconds(3)),
                        forwardSession.NaturalDuration);
                    Utils.ShowMessageToast(mediaElement.MediaPlayer.PlaybackSession.Position.Hours.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.Position.Minutes.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.Position.Seconds.ToString("00"), 3000);
                    break;
                case Windows.System.VirtualKey.Down:
                    {
                        var volume = mediaElement.MediaPlayer.Volume - 0.1;
                        SetVolume(volume);
                        Utils.ShowMessageToast("音量:" + mediaElement.MediaPlayer.Volume.ToString("P"), 3000);
                    }
                    break;
                case Windows.System.VirtualKey.Escape:
                    if (MTC.IsFullWindow)
                    {
                        ApplicationView.GetForCurrentView().ExitFullScreenMode();
                    }
                    break;

                case Windows.System.VirtualKey.F11:
                case Windows.System.VirtualKey.Enter:
                    if (!MTC.IsFullWindow)
                    {
                        MTC.ToFull();
                        //ApplicationView.GetForCurrentView().TryEnterFullScreenMode();

                    }
                    else
                    {
                        MTC.ExitFull();
                        //ApplicationView.GetForCurrentView().ExitFullScreenMode();

                    }
                    break;
                //跳过OP 90秒
                case Windows.System.VirtualKey.O:
                case Windows.System.VirtualKey.P:
                    {
                        var session = mediaElement.MediaPlayer.PlaybackSession;
                        session.Position = PlaybackPosition.Clamp(
                            session.Position.Add(TimeSpan.FromSeconds(90)),
                            session.NaturalDuration);
                        Utils.ShowMessageToast(session.Position.Hours.ToString("00") + ":" + session.Position.Minutes.ToString("00") + ":" + session.Position.Seconds.ToString("00"), 3000);
                    }
                    break;
                //打开关闭弹幕
                case Windows.System.VirtualKey.I:
                case Windows.System.VirtualKey.F9:
                    {
                        MTC.OpenOrCloseDanmaku();
                    }
                    break;
                //上一话
                case (Windows.System.VirtualKey)188:
                case Windows.System.VirtualKey.N:
                    if (gv_play.SelectedIndex == 0)
                    {
                        Utils.ShowMessageToast("前面没有了");
                        return;
                    }
                    gv_play.SelectedIndex -= 1;
                    break;
                //下一话
                case (Windows.System.VirtualKey)190:
                case Windows.System.VirtualKey.M:
                    if (gv_play.SelectedIndex == gv_play.Items.Count - 1)
                    {
                        Utils.ShowMessageToast("后面没有了");
                        return;
                    }
                    gv_play.SelectedIndex += 1;
                    break;
                case Windows.System.VirtualKey.F8:
                case Windows.System.VirtualKey.F10:
                    CaptureVideo();
                    break;
                default:
                    break;
            }
        }



        private void ReleaseSystemMediaTransportControls()
        {
            ReleaseSystemMediaTransportControls(mediaPlayer);
        }

        private void ReleaseSystemMediaTransportControls(MediaPlayer player)
        {
            if (player != null)
            {
                player.CommandManager.IsEnabled = false;
                var controls = player.SystemMediaTransportControls;
                controls.PlaybackStatus = MediaPlaybackStatus.Closed;
                controls.DisplayUpdater.ClearAll();
                controls.IsEnabled = false;
            }
        }

        private DisplayRequest dispRequest = null;//保持屏幕常亮
        protected async override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            CoreWindow.GetForCurrentThread().KeyDown += PlayerPage_KeyDown;
            CoreWindow.GetForCurrentThread().KeyUp += PlayerPage_KeyUp;
            Window.Current.VisibilityChanged += PlayerPage_VisibilityChanged;
            this.Frame.Visibility = Visibility.Visible;
            int flag = 1;
            while (true)
            {
                if (_isExiting)
                {
                    return;
                }
                if (danmu != null)
                {
                    break;
                }
                if (flag >= 100)
                {
                    MessageDialog messageDialog = new MessageDialog("播放组件似乎加载失败了,是否报告开发者？");
                    messageDialog.Commands.Add(new UICommand("确定", (sender) => { LogHelper.WriteLog("无法初始化播放器", LogType.ERROR); }));
                    messageDialog.Commands.Add(new UICommand("取消"));
                    await messageDialog.ShowAsync();
                    flag = 1;
                }
                await Task.Delay(100);
                if (_isExiting)
                {
                    return;
                }
                flag++;
            }

            // CheckNetwork();
            //await Task.sp_View(200);
            if (e.NavigationMode == NavigationMode.New)
            {
                object[] obj = e.Parameter as object[];
                var ls = obj[0] as List<PlayerModel>;
                var index = (int)obj[1];

                var startFromBeginning = obj.Length > 2 && obj[2] is bool fromBeginning && fromBeginning;
                LoadPlayer(ls, index, startFromBeginning);
                sp_View.Focus(FocusState.Pointer);
            }

        }
        private void BeginExit()
        {
            _isExiting = true;
            playbackUnlockTimer.Stop();
            UpdatePlaybackLockVisibility();
            if (isPlaybackLocked)
            {
                SetPlaybackLocked(false);
            }
            playbackRequestGate.Invalidate();
            CancelDanmakuLoading();
            pendingPlaybackRestoreState = null;
            mediaPlayer?.Pause();
        }

        protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
        {
            base.OnNavigatingFrom(e);
            try
            {
                if (!_isExiting)
                {
                    BeginExit();
                    _ = ClosePlayerAsync();
                }
                //Debug.WriteLine("开始返回");
                CoreWindow.GetForCurrentThread().KeyDown -= PlayerPage_KeyDown;
                CoreWindow.GetForCurrentThread().KeyUp -= PlayerPage_KeyUp;
                Window.Current.VisibilityChanged -= PlayerPage_VisibilityChanged;
                this.Frame.Visibility = Visibility.Collapsed;
                MusicHelper.ActivatePausedMusic();

                //mediaElement.Stop();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("关闭播放页失败", LogType.ERROR, ex);
            }
        }

        private async Task CheckNetwork()
        {
            if (SystemHelper.GetNetWorkType() == NetworkType.Other && SettingHelper.Get_Use4GPlay())
            {
                var md = new MessageDialog("当前使用的是数据网络，是否继续播放？\r\n可到设置中关闭此提醒", "播放询问");
                md.Commands.Add(new UICommand("确定", new UICommandInvokedHandler((e) => { })));
                md.Commands.Add(new UICommand("取消", new UICommandInvokedHandler((e) => { this.Frame.GoBack(); return; })));
                await md.ShowAsync();
            }
        }


        private NSDanmaku.Controls.Danmaku danmu;
        DanmakuParse danmakuParse;
        DispatcherTimer timer;
        DispatcherTimer timer_Date;
        List<PlayerModel> playList;
        List<NSDanmaku.Model.DanmakuModel> DanMuPool = null;
        List<BasDanmakuModel> BasDanmuPool = new List<BasDanmakuModel>();
        /// <summary>BAS 弹幕控件。由 EnsureBasDanmakuControl 按需创建，开关关闭时整体释放</summary>
        BasDanmakuControl basDanmakuControl;
        /// <summary>M8 弹幕控件。有脚本时创建，清除脚本或退出时整体释放</summary>
        ScriptDanmakuControl scriptDanmakuControl;
        List<InteractiveDanmakuModel> interactiveDanmakuPool = new List<InteractiveDanmakuModel>();
        InteractiveDanmakuModel currentInteractiveDanmaku;
        PlaybackEventTimeline<NSDanmaku.Model.DanmakuModel> danmakuTimeline;
        int danmakuPoolVersion;
        readonly DanmakuDensityFilter danmakuDensityFilter = new DanmakuDensityFilter();
        DanmakuFilterRules danmakuFilterRules = new DanmakuFilterRules(null, null, null);
        bool danmakuSettingsSubscribed;
        int mergeDanmakuSecond = -1;
        PlayerModel playNow;
        InteractionVideo interactionVideo;
        NodeInfo nodeInfo;
        //int _index = 0;

        bool LoadDanmu = true;
        int LastPost = 0;
        bool settingFlag = true;
        BrightnessOverride bo;
        double _brightness;
        double Brightness
        {
            get => _brightness;
            set
            {
                _brightness = value;
                //if (bo != null && bo.IsSupported)
                //{
                //    // 0-dark => 1-light
                //    bo.SetBrightnessLevel(1 - value, DisplayBrightnessOverrideOptions.None);
                //}
                //else
                //{
                // 0-light => 1-dark
                MTC.Brightness = value;
                //}
            }
        }

        public async void LoadPlayer(List<PlayerModel> par, int index, bool startFromBeginning = false)
        {


            await Task.Delay(200);
            if (_isExiting)
            {
                return;
            }
            danmu = MTC.myDanmaku;
            ApplyOrdinaryDanmakuSuppression();

            UpdateSetting();
            //if (timer == null)
            //{
            //    timer = new DispatcherTimer();
            //    timer.Interval = new TimeSpan(0, 0, 1);
            //    timer.Tick += Timer_Tick;
            //    timer.Start();
            //}
            if (timer_Date == null)
            {
                timer_Date = new DispatcherTimer();
                timer_Date.Interval = TimeSpan.FromMilliseconds(100);
                timer_Date.Tick += Timer_Date_Tick; ;
                timer_Date.Start();
            }
            if (dispRequest == null)
            {
                // 用户观看视频，需要保持屏幕的点亮状态
                dispRequest = new DisplayRequest();
                dispRequest.RequestActive(); // 激活显示请求
            }
            if (SettingHelper.Get_QZHP())
            {
                DisplayInformation.AutoRotationPreferences = (DisplayOrientations)5;
            }

            if (SettingHelper.Get_AutoFull())
            {
                MTC.ToFull();
                //mediaElement.IsFullWindow = true;
            }

            playList = par;
            playNow = playList[index];
            if (playNow.isInteraction)
            {
                interactionVideo = new InteractionVideo(playNow.Aid, playNow.graph_version);
                nodeInfo = await interactionVideo.GetNodes(playNow.node_id);
                if (_isExiting)
                {
                    return;
                }
                gridview_node.ItemsSource = nodeInfo?.edges?.choices;
                gv_story_list.ItemsSource = nodeInfo?.story_list;
                settingStorylist = true;
                gv_story_list.SelectedItem = nodeInfo.story_list.FirstOrDefault(x => x.node_id == nodeInfo.node_id);
                settingStorylist = false;
            }

            //  btn_HideInfo.Visibility = Visibility.Collapsed;
            //   btn_ShowInfo.Visibility = Visibility.Collapsed;
            mediaElement.AutoPlay = true;

            gv_play.ItemsSource = playList;
            SelectVideo(playNow, startFromBeginning);


            //DisplayInformation.AutoRotationPreferences = (DisplayOrientations)5;

        }

        private async Task ClosePlayerAsync()
        {
            if (danmakuSettingsSubscribed)
            {
                ApplicationData.Current.LocalSettings.Values.MapChanged -= DanmakuSettings_MapChanged;
                danmakuSettingsSubscribed = false;
            }
            var currentItem = playNow;
            var progressValue = mediaPlayer == null
                ? 0
                : Convert.ToInt32(mediaPlayer.PlaybackSession.Position.TotalSeconds);
            try
            {
                if (dispRequest != null)
                {
                    dispRequest.RequestRelease();
                    dispRequest = null;
                }
                if (mediaPlayer != null)
                {
                    SettingHelper.Set_Volume(mediaPlayer.Volume);
                }
                SettingHelper.Set_Light(Brightness);
                ApplicationView.GetForCurrentView().ExitFullScreenMode();
                DisplayInformation.AutoRotationPreferences = DisplayOrientations.None;
                if (timer != null)
                {
                    timer.Stop();
                    timer = null;
                }
                if (timer_Date != null)
                {
                    timer_Date.Stop();
                    timer_Date.Tick -= Timer_Date_Tick;
                    timer_Date = null;
                }
                if (bo != null)
                {
                    bo.IsSupportedChanged -= Bo_IsSupportedChanged;
                    if (bo.IsOverrideActive)
                        bo.StopOverride();
                    bo = null;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("释放播放页资源失败", LogType.ERROR, ex);
            }
            finally
            {
                DisposeMediaPlayer(true);
                try
                {
                    ClearBiliJumpAds();
                    ClearSubTitle();
                    ClearBasDanmaku();
                    ResetPositionDanmakuPool();
                    ClearScriptDanmaku();
                    //退出视频时确定性地关掉 BAS 弹幕的 WebView2。
                    //控件自身的 Unloaded 也会兜底释放，但那条路径依赖页面被移出可视树，
                    //这里显式释放更直接，不会留下 Chromium 进程
                    ReleaseBasDanmakuControl();
                    ClearInteractiveDanmaku();
                    MTC.timer2.Stop();
                    MTC.ControlPanelVisibilityChanged -= MTC_ControlPanelVisibilityChanged;
                    MTC.DanmuLoaded -= MTC_DanmuLoaded;
                    Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
                    DisplayInformation.AutoRotationPreferences = DisplayOrientations.None;
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLog("释放播放页界面资源失败", LogType.ERROR, ex);
                }
            }

            if (currentItem != null)
            {
                await ReportHistory(currentItem, progressValue);
            }
        }

        /// <summary>
        /// 上传播放记录
        /// </summary>
        /// <param name="progress"></param>
        /// <returns></returns>
        private async Task ReportHistory(int progress)
        {
            await ReportHistory(playNow, progress);
        }

        private async Task ReportHistory(PlayerModel item, int progress)
        {
            try
            {
                if (item == null)
                {
                    return;
                }

                UpdateLocalHistory(item, progress);
                var api = playerAPI.SeasonHistoryReport(item.Aid, item.Mid, progress, item.banId, item.episode_id, item.playMode == PlayMode.Video ? 3 : 4);
                await api.Request();
                Debug.WriteLine(progress);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("上传播放记录失败", LogType.ERROR, ex);
            }
        }

        private void UpdateLocalHistory(int progress)
        {
            UpdateLocalHistory(playNow, progress);
        }

        private void UpdateLocalHistory(PlayerModel item, int progress)
        {
            if (item == null)
            {
                return;
            }

            var storedProgress = PlaybackHistory.GetStoredProgress(item.isInteraction, progress);
            var id = item.Mid;
            if (!string.IsNullOrEmpty(item.episode_id))
            {
                //加EP是防止EPID与CID重复
                id = "ep" + item.episode_id;
            }
            var record = SqlHelper.GetVideoWatchRecord(id);
            if (record != null)
            {
                if (storedProgress != 0)
                {
                    record.Post = storedProgress;
                }
                record.viewTime = DateTime.Now;
                SqlHelper.UpdateVideoWatchRecord(record);
            }
            else
            {
                SqlHelper.AddVideoWatchRecord(new ViewPostHelperClass()
                {
                    epId = id,
                    Post = storedProgress,
                    viewTime = DateTime.Now
                });
            }
        }


        public void UpdateSetting()
        {
            //if (!SettingHelper.IsPc())
            //{
            //    btn_ShowInfo.Visibility = Visibility.Collapsed;
            //    btn_HideInfo.Visibility = Visibility.Collapsed;
            //    // danmu.fontSize = 16;
            //}
            settingFlag = true;

            LegacyPlayback.ForceSoftwareDecode = SettingHelper.Get_ForceVideo();

            RefreshDanmakuFilterRules();
            var danmuSpeed = SettingHelper.Get_DMSpeed();
            var danmuFont = SettingHelper.Get_DanmuFont();
            var danmuBold = SettingHelper.Get_BoldDanmu();
            slider_DanmuSize.Value = SettingHelper.Get_NewDMSize();
            slider_Num.Value = SettingHelper.Get_DMNumber();
            slider_DanmuTran.Value = SettingHelper.Get_NewDMTran();
            slider_DanmuSpeed.Value = danmuSpeed;
            cb_Style.SelectedIndex = SettingHelper.Get_DMStyle();

            sw_DanmuBorder.IsOn = SettingHelper.Get_DMBorder();
            sw_MergeDanmu.IsOn = SettingHelper.Get_MergeDanmu();
            mergeDanmu = sw_MergeDanmu.IsOn;

            sw_DanmuNotSubtitle.IsOn = SettingHelper.Get_DanmuNotSubtitle();
            if (danmu != null)
            {
                danmu.DanmakuArea = sw_DanmuNotSubtitle.IsOn ? 0.5 : 1.0;
                danmu.DanmakuDuration = Math.Max(1, Convert.ToInt32(danmuSpeed));
                danmu.DanmakuFontFamily = danmuFont;
                danmu.DanmakuBold = danmuBold;
                danmu.DanmakuRenderCompatibilityMode = SettingHelper.Get_DanmakuRenderCompatibilityMode();
            }

            UpdateInteractiveDanmakuTypeSummary();
            sw_UseNewDanmakuInterface.IsOn = SettingHelper.Get_UseNewDanmakuInterface();
            sw_DanmakuRenderCompatibilityMode.IsOn = SettingHelper.Get_DanmakuRenderCompatibilityMode();

            sw_BoldDanmu.IsOn = danmuBold;

            sw_UseDASH.IsOn = SettingHelper.Get_UseDASH();
            SetDASHVideoCodecSelection(SettingHelper.Get_DASHVideoCodecPreference());
            sw_DASHForceVideoCodec.IsOn = SettingHelper.Get_DASHForceVideoCodec();
            sw_ForceVideo.IsOn = SettingHelper.Get_ForceVideo();

            List<string> fonts = SystemHelper.GetSystemFontFamilies();
            cb_Font.ItemsSource = fonts;
            cb_SubtitleFont.ItemsSource = fonts;
            var danmuFontIndex = fonts.IndexOf(danmuFont);
            if (danmuFontIndex < 0)
            {
                danmuFontIndex = fonts.IndexOf(cb_Font.FontFamily.Source);
            }
            cb_Font.SelectedIndex = danmuFontIndex;
            if (SettingHelper.Get_SubtitleFontFamily() != "")
            {
                cb_SubtitleFont.SelectedIndex = fonts.IndexOf(SettingHelper.Get_SubtitleFontFamily());
            }
            else
            {
                cb_Font.SelectedIndex = fonts.IndexOf(cb_Font.FontFamily.Source);
            }

            var subColor = SettingHelper.Get_SubtitleColor();
            foreach (ComboBoxItem item in cb_SubtitleColor.Items)
            {
                if (item.Tag.ToString() == subColor)
                {
                    cb_SubtitleColor.SelectedItem = item;
                    break;
                }
            }
            slider_SubtitleTran.Value = SettingHelper.Get_SubtitleBgTran();
            slider_SubtitleSize.Value = SettingHelper.Get_SubtitleSize();

            //mediaElement.MediaPlayer.Volume = SettingHelper.Get_Volume();
            SetVolume(SettingHelper.Get_Volume());
            bo = BrightnessOverride.GetForCurrentView();
            if (bo.IsSupported)
            {
                bo.StartOverride();
            }
            bo.IsSupportedChanged += Bo_IsSupportedChanged;
            Brightness = SettingHelper.Get_Light();

            DanmuNum = SettingHelper.Get_DMNumber();
            rb_defu.IsChecked = true;
            btn_ViewPost.Visibility = Visibility.Collapsed;

            //danmu.borderStyle = (NSDanmaku.Model.DanmakuBorderStyle)SettingHelper.Get_DMStyle();
            // 弹幕层可见性与入口摘要都由位置类型掩码推导
            ApplyDanmakuLocationVisibility();

            var danmuStatus = SettingHelper.Get_DMStatus();
            if (danmuStatus)
            {
                danmu.Visibility = Visibility.Visible;
                LoadDanmu = true;
            }
            else
            {
                danmu.Visibility = Visibility.Collapsed;
                LoadDanmu = false;
            }
            settingFlag = false;
            if (!danmakuSettingsSubscribed)
            {
                ApplicationData.Current.LocalSettings.Values.MapChanged += DanmakuSettings_MapChanged;
                danmakuSettingsSubscribed = true;
            }
        }

        private void Bo_IsSupportedChanged(BrightnessOverride sender, object args)
        {
            //if (bo.IsSupported)
            //{
            //    MTC.Brightness = 0;
            //    bo.SetBrightnessLevel(1 - Brightness, DisplayBrightnessOverrideOptions.None);
            //}
            //else
            //{
            MTC.Brightness = Brightness;
            //}
        }

        bool hidePointerFlag = false;
        bool isPlaybackRateFlyoutOpen;
        int DanmuNum = 0;
        bool mergeDanmu = false;
        // 弹幕位置类型掩码的本地副本：ShowDanmaku 每条弹幕都要判定，避免高频读 LocalSettings
        int danmakuLocationMask = -1;
        bool ordinaryDanmakuSuppressed;
        int danmakuDisplayVersion;
        List<string> sended = new List<string>();

        /// <summary>
        /// 创建 BAS 弹幕控件并挂进宿主容器。控件必须每次新建：Release() 里 Close() 后的
        /// CoreWebView2 是终态，同一个实例无法再初始化。
        /// </summary>
        private bool EnsureBasDanmakuControl()
        {
            if (basDanmakuControl != null)
            {
                return true;
            }

            if (basDanmakuHost == null)
            {
                return false;
            }

            var control = new BasDanmakuControl();
            control.ActionRequested += BasDanmakuControl_ActionRequested;
            basDanmakuControl = control;
            basDanmakuHost.Children.Add(control);
            return true;
        }

        /// <summary>
        /// 释放 BAS 弹幕控件并结束它的 WebView2。Release() 是终态，之后要显示只能重新创建。
        /// BasDanmuPool 保留，重新打开时不必重新请求数据。
        /// </summary>
        private void ReleaseBasDanmakuControl()
        {
            var control = basDanmakuControl;
            if (control == null)
            {
                return;
            }

            //先摘掉引用再释放：移除出可视树会触发 Unloaded，释放逻辑有回调进来
            basDanmakuControl = null;
            control.ActionRequested -= BasDanmakuControl_ActionRequested;
            basDanmakuHost?.Children.Remove(control);
            control.Release();
        }

        private void SetBasDanmakuPool(IEnumerable<BasDanmakuModel> pool)
        {
            BasDanmuPool = (pool ?? Enumerable.Empty<BasDanmakuModel>())
                .Where(item => item != null
                    && !string.IsNullOrWhiteSpace(item.text)
                    && item.stime >= 0)
                .OrderBy(item => item.stime)
                .ToList();
            ResetBasDanmakuPositionTracking();
            ResetBasDanmakuWindow();

            if (!SettingHelper.Get_BasDanmakuEnabled()
                || !EnsureBasDanmakuControl())
            {
                return;
            }

            var session = mediaPlayer?.PlaybackSession;
            var position = session == null ? 0 : session.Position.TotalSeconds;
            var shouldPlay = session != null
                && session.PlaybackState == MediaPlaybackState.Playing
                && LoadDanmu;
            EnsureBasDanmakuWindow(position, shouldPlay, true);
        }

        private void ClearBasDanmaku()
        {
            BasDanmuPool = new List<BasDanmakuModel>();
            ResetBasDanmakuPositionTracking();
            ResetBasDanmakuWindow();
            if (basDanmakuControl != null)
            {
                _ = basDanmakuControl.ClearAsync();
            }
        }

        private void SyncBasDanmakuPosition()
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null || basDanmakuControl == null)
            {
                return;
            }

            var position = Math.Max(0, session.Position.TotalSeconds);
            var now = DateTime.UtcNow;
            var shouldPlay = session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu;
            var windowReplaced = EnsureBasDanmakuWindow(position, shouldPlay, false);
            var shouldSeek = lastBasDanmakuPosition < 0;
            if (!shouldSeek && session.PlaybackState == MediaPlaybackState.Playing)
            {
                var elapsed = Math.Max(0, (now - lastBasDanmakuPositionAt).TotalSeconds);
                var expected = lastBasDanmakuPosition + elapsed * GetBasDanmakuPlaybackRate();
                shouldSeek = Math.Abs(position - expected) > 1.25;
            }
            else if (!shouldSeek)
            {
                shouldSeek = Math.Abs(position - lastBasDanmakuPosition) > 0.25;
            }

            if (shouldSeek)
            {
                if (!windowReplaced)
                {
                    _ = basDanmakuControl.SeekAsync(
                        position,
                        shouldPlay,
                        GetBasDanmakuPlaybackRate());
                }
            }

            lastBasDanmakuPosition = position;
            lastBasDanmakuPositionAt = now;
        }

        private void SyncBasDanmakuPlaybackState()
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null || basDanmakuControl == null)
            {
                return;
            }

            var position = Math.Max(0, session.Position.TotalSeconds);
            var shouldPlay = session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu;
            _ = basDanmakuControl.SetPlaybackStateAsync(
                position,
                shouldPlay,
                GetBasDanmakuPlaybackRate());
            lastBasDanmakuPosition = position;
            lastBasDanmakuPositionAt = DateTime.UtcNow;
        }

        private bool EnsureBasDanmakuWindow(
            double position,
            bool shouldPlay,
            bool force)
        {
            //开关关闭时不应该有控件；有残留说明状态没同步，直接放行会被重新拉起 WebView2
            if (basDanmakuControl == null
                || !SettingHelper.Get_BasDanmakuEnabled())
            {
                return false;
            }

            position = Math.Max(0, position);
            if (!force && IsBasDanmakuWindowCurrent(position))
            {
                return false;
            }

            var windowStart = Math.Max(0, position - BasDanmakuLookbackSeconds);
            var windowEnd = position + BasDanmakuLookaheadSeconds;
            var items = BasDanmuPool
                .Where(item => item.stime >= windowStart && item.stime <= windowEnd)
                .ToList();
            basDanmakuWindowStart = windowStart;
            basDanmakuWindowEnd = windowEnd;
            _ = basDanmakuControl.ReplaceAsync(
                items,
                position,
                shouldPlay,
                LoadDanmu,
                GetBasDanmakuPlaybackRate());
            return true;
        }

        private bool IsBasDanmakuWindowCurrent(double position)
        {
            return basDanmakuWindowStart >= 0
                && basDanmakuWindowEnd >= basDanmakuWindowStart
                && position >= basDanmakuWindowStart
                && position < basDanmakuWindowEnd - BasDanmakuWindowRefreshThresholdSeconds;
        }

        private void ResetBasDanmakuWindow()
        {
            basDanmakuWindowStart = -1;
            basDanmakuWindowEnd = -1;
        }

        private void ResetBasDanmakuPositionTracking()
        {
            lastBasDanmakuPosition = -1;
            lastBasDanmakuPositionAt = DateTime.UtcNow;
        }

        private double GetBasDanmakuPlaybackRate()
        {
            var rate = mediaPlayer?.PlaybackSession.PlaybackRate ?? slider_Rate?.Value ?? 1;
            return double.IsNaN(rate) || double.IsInfinity(rate) || rate <= 0 ? 1 : rate;
        }

        /// <summary>
        /// 注入脚本弹幕集合。脚本条数少，不做 BAS 那样的时间窗，全集交给宿主自调度。
        /// 这是**手动加载**入口（菜单），会替换掉手动来源、保留视频下发的来源。
        /// </summary>
        private void SetScriptDanmakuPool(IEnumerable<ScriptDanmakuModel> pool)
        {
            manualScriptDanmakuPool = ScriptDanmakuService.Normalize(pool).ToList();
            ApplyScriptDanmakuPool();
        }

        private bool EnsureScriptDanmakuControl()
        {
            if (_isExiting || scriptDanmakuHost == null)
            {
                return false;
            }

            if (scriptDanmakuControl != null)
            {
                return true;
            }

            var control = new ScriptDanmakuControl();
            control.ActionRequested += ScriptDanmakuControl_ActionRequested;
            control.ErrorReported += ScriptDanmakuControl_ErrorReported;
            control.LogReported += ScriptDanmakuControl_LogReported;
            control.OrdinaryDanmakuSuppressionChanged += ScriptDanmakuControl_OrdinaryDanmakuSuppressionChanged;
            scriptDanmakuControl = control;
            scriptDanmakuHost.Children.Add(control);
            // 新控件没有旧快照，先保留当前池子，ReplaceAsync 初始化后会自动补投。
            SyncScriptDanmakuComments();
            return true;
        }

        private void ReleaseScriptDanmakuControl()
        {
            var control = scriptDanmakuControl;
            if (control == null)
            {
                return;
            }

            // 移出可视树也会触发 Unloaded，先清引用并解绑，再幂等释放。
            scriptDanmakuControl = null;
            control.ActionRequested -= ScriptDanmakuControl_ActionRequested;
            control.ErrorReported -= ScriptDanmakuControl_ErrorReported;
            control.LogReported -= ScriptDanmakuControl_LogReported;
            control.OrdinaryDanmakuSuppressionChanged -= ScriptDanmakuControl_OrdinaryDanmakuSuppressionChanged;
            ordinaryDanmakuSuppressed = false;
            ApplyOrdinaryDanmakuSuppression();
            scriptDanmakuHost?.Children.Remove(control);
            control.Release();
        }

        /// <summary>
        /// 注入当前视频下发的 mode=8 代码弹幕。为空时**不动**已有池子——
        /// 大部分视频没有代码弹幕，若照常推空池会把用户手动加载的脚本冲掉。
        /// </summary>
        private void SetVideoScriptDanmakuPool(IEnumerable<ScriptDanmakuModel> pool)
        {
            var items = ScriptDanmakuService.Normalize(pool).ToList();
            if (items.Count == 0 && scriptDanmakuPoolFromVideo.Count == 0)
            {
                return;
            }

            scriptDanmakuPoolFromVideo = items;
            ApplyScriptDanmakuPool();
        }

        /// <summary>
        /// 两个来源（手动加载 / 视频下发）合并后推给宿主，按 id 去重。
        /// </summary>
        private void ApplyScriptDanmakuPool()
        {
            var merged = new List<ScriptDanmakuModel>();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in manualScriptDanmakuPool.Concat(scriptDanmakuPoolFromVideo))
            {
                var identity = string.IsNullOrWhiteSpace(item.id)
                    ? "value|" + item.stime.ToString("R", CultureInfo.InvariantCulture) + "|" + item.code
                    : "id|" + item.id;
                if (identities.Add(identity))
                {
                    merged.Add(item);
                }
            }

            scriptDanmuPool = merged.OrderBy(item => item.stime).ToList();
            scriptDanmakuSeekState.Reset();
            lastScriptDanmakuPosition = -1;
            lastScriptDanmakuPositionAt = DateTime.UtcNow;
            ReplaceScriptDanmakuWindow();
        }

        /// <summary>
        /// 换集 / 换播放源时清空全部代码弹幕（含用户手动加载的那份）——
        /// 脚本是按某个视频的时间轴写的，跟着换集保留只会错位。
        /// </summary>
        private void ClearScriptDanmaku(bool clearVideoInfo = true)
        {
            if (clearVideoInfo)
            {
                videoScriptDanmakuCount = 0;
                scriptDanmakuDiagnostics.Clear();
                RefreshScriptDanmakuInfo();
            }
            manualScriptDanmakuPool = new List<ScriptDanmakuModel>();
            scriptDanmakuPoolFromVideo = new List<ScriptDanmakuModel>();
            scriptDanmuPool = new List<ScriptDanmakuModel>();
            scriptDanmakuSeekState.Reset();
            lastScriptDanmakuPosition = -1;
            lastScriptDanmakuPositionAt = DateTime.UtcNow;
            ReleaseScriptDanmakuControl();
        }

        private void ReplaceScriptDanmakuWindow()
        {
            if (scriptDanmuPool.Count == 0)
            {
                ReleaseScriptDanmakuControl();
                return;
            }

            if (!EnsureScriptDanmakuControl())
            {
                return;
            }

            var session = mediaPlayer?.PlaybackSession;
            var position = session == null ? 0 : Math.Max(0, session.Position.TotalSeconds);
            var shouldPlay = session != null
                && session.PlaybackState == MediaPlaybackState.Playing
                && LoadDanmu;
            // 弹幕可能先于 MediaOpened 返回，先用分 P 元数据补足长脚本的运行窗口。
            var videoDuration = session?.NaturalDuration.TotalSeconds ?? 0;
            if (videoDuration <= 0) videoDuration = playNow?.Duration ?? 0;

            _ = scriptDanmakuControl.ReplaceAsync(
                scriptDanmuPool,
                position,
                shouldPlay,
                LoadDanmu,
                GetScriptDanmakuPlaybackRate(),
                videoDuration);
        }

        private void SyncScriptDanmakuPosition()
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null || scriptDanmakuControl == null || scriptDanmuPool.Count == 0)
            {
                return;
            }

            var position = Math.Max(0, session.Position.TotalSeconds);
            var now = DateTime.UtcNow;
            var shouldPlay = session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu;
            var observation = scriptDanmakuSeekState.Observe(position);
            if (observation == ScriptSeekObservation.Pending) return;
            if (observation == ScriptSeekObservation.Confirmed)
            {
                // 目标已经由 SeekFromScriptDanmaku 显式投递，确认只同步状态，不能再手动 seek。
                lastScriptDanmakuPosition = position;
                lastScriptDanmakuPositionAt = now;
                _ = scriptDanmakuControl.SetPlaybackStateAsync(position, shouldPlay, GetScriptDanmakuPlaybackRate());
                return;
            }
            var shouldSeek = lastScriptDanmakuPosition < 0;
            if (!shouldSeek && session.PlaybackState == MediaPlaybackState.Playing)
            {
                var elapsed = Math.Max(0, (now - lastScriptDanmakuPositionAt).TotalSeconds);
                var expected = lastScriptDanmakuPosition
                    + elapsed * GetScriptDanmakuPlaybackRate();
                shouldSeek = Math.Abs(position - expected) > 1.25;
            }
            else if (!shouldSeek)
            {
                shouldSeek = Math.Abs(position - lastScriptDanmakuPosition) > 0.25;
            }

            if (shouldSeek)
            {
                _ = scriptDanmakuControl.SeekAsync(
                    position,
                    shouldPlay,
                    GetScriptDanmakuPlaybackRate());
            }

            lastScriptDanmakuPosition = position;
            lastScriptDanmakuPositionAt = now;
        }

        private void SyncScriptDanmakuPlaybackState()
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null || scriptDanmakuControl == null || scriptDanmuPool.Count == 0)
            {
                return;
            }

            // seek 期间 Buffering/Playing 事件可能仍读到旧位置，只同步请求的目标。
            var position = scriptDanmakuSeekState.TargetSeconds ?? Math.Max(0, session.Position.TotalSeconds);
            var shouldPlay = session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu;
            _ = scriptDanmakuControl.SetPlaybackStateAsync(
                position,
                shouldPlay,
                GetScriptDanmakuPlaybackRate());
            lastScriptDanmakuPosition = position;
            lastScriptDanmakuPositionAt = DateTime.UtcNow;
        }

        private double GetScriptDanmakuPlaybackRate()
        {
            var rate = mediaPlayer?.PlaybackSession.PlaybackRate ?? slider_Rate?.Value ?? 1;
            return double.IsNaN(rate) || double.IsInfinity(rate) || rate <= 0 ? 1 : rate;
        }

        private void SetDanmakuPool(
            List<NSDanmaku.Model.DanmakuModel> pool,
            bool includeCurrentPosition = true)
        {
            // 独立快照供后台排序和脚本序列化读取，追加弹幕时不再就地修改。
            DanMuPool = pool == null
                ? new List<NSDanmaku.Model.DanmakuModel>()
                : new List<NSDanmaku.Model.DanmakuModel>(pool);
            positionDanmakuPoolReady = false;
            danmu?.SetPositionDanmakuList(null);
            var version = ++danmakuPoolVersion;
            _ = PrepareDanmakuTimelineAsync(DanMuPool, version, includeCurrentPosition);
            SyncScriptDanmakuComments();
        }

        private async Task PrepareDanmakuTimelineAsync(
            List<NSDanmaku.Model.DanmakuModel> pool,
            int version,
            bool includeCurrentPosition)
        {
            try
            {
                var timeline = await Task.Run(() =>
                    new PlaybackEventTimeline<NSDanmaku.Model.DanmakuModel>(
                        pool.Where(item => item != null && item.location != NSDanmaku.Model.DanmakuLocation.Position), item => item.time));
                if (version != danmakuPoolVersion || _isExiting)
                {
                    return;
                }

                danmakuTimeline = timeline;
                // 以准备完成时的实际播放位置复位，避免补发准备期间已经过去的弹幕。
                ResetDanmakuTimeline(includeCurrentPosition);
                positionDanmakuPoolReady = true;
                RefreshPositionDanmakuPool();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("准备弹幕时间轴失败", LogType.ERROR, ex);
            }
        }

        /// <summary>
        /// 把当前弹幕池推给脚本弹幕宿主（脚本侧 <c>Player.commentList</c>）。
        /// 未加载脚本时控件不创建 WebView2，这一路是零开销；快照由控件保留，
        /// 之后加载脚本时会在 reset 之后自动补投（见 ScriptDanmakuControl.PushDanmakuBatchAsync）。
        /// 分页加载会多次走到这里，控件按快照版本合并过期投递。
        /// </summary>
        private void SyncScriptDanmakuComments()
        {
            var pool = DanMuPool;
            if (pool == null)
            {
                return;
            }

            // 保留惰性投影：无代码弹幕时只保留快照；需要投递时由控件在后台转换。
            // 捕获不可变规则和位置掩码，后台枚举不读取 UI 或变化中的设置。
            var rules = danmakuFilterRules;
            var mask = danmakuLocationMask;
            var comments = pool.Select(item => ToScriptDanmakuComment(item, rules, mask));
            _ = scriptDanmakuControl?.PushDanmakuBatchAsync(comments);
        }

        /// <summary>"#RRGGBB" 形式的颜色串 → 0xRRGGBB。解析失败时回退到白色。</summary>
        private static int ToScriptDanmakuColor(string value)
        {
            try
            {
                var color = value.ToColor();
                return (color.R << 16) | (color.G << 8) | color.B;
            }
            catch (Exception)
            {
                return 0xFFFFFF;
            }
        }

        /// <summary>NSDanmaku 的弹幕模型 → 脚本宿主消费的 M8 CommentData 形状。</summary>
        private static ScriptDanmakuComment ToScriptDanmakuComment(
            NSDanmaku.Model.DanmakuModel item, DanmakuFilterRules rules, int mask)
        {
            if (item == null)
            {
                return null;
            }

            int poolNumber;
            if (!int.TryParse(item.pool, out poolNumber))
            {
                poolNumber = 0;
            }

            var blockType = GetDanmakuBlockType(item, rules, mask);
            return new ScriptDanmakuComment
            {
                txt = item.text ?? string.Empty,
                time = item.time,
                color = (item.color.R << 16) | (item.color.G << 8) | item.color.B,
                pool = poolNumber,
                mode = ToDanmakuMode(item.location),
                fontSize = item.size,
                blocked = blockType.HasValue,
                blockType = blockType ?? 0
            };
        }

        /// <summary>
        /// 弹幕位置 → B 站的 mode 数值（M8 的 CommentData.mode 用的是这个编号：
        /// 1 滚动 / 4 底部 / 5 顶部 / 6 逆向 / 7 定位）。
        /// 对应关系与 <c>BiliDanmakuService.TryToLocation</c> 的解析互为反向，
        /// 不要改用 DanmakuLocation 的枚举序号——两者的编号不是一套。
        /// 已知的信息损失：解析时 mode 1/2/3 都被归成 Scroll，池子里不再保留原始 mode，
        /// 因此脚本看到的一律是 1（mode 2/3 的不同滚动速度在 NSDanmaku 侧另有实现）。
        /// </summary>
        private static int ToDanmakuMode(NSDanmaku.Model.DanmakuLocation location)
        {
            switch (location)
            {
                case NSDanmaku.Model.DanmakuLocation.Top:
                    return 5;
                case NSDanmaku.Model.DanmakuLocation.Bottom:
                    return 4;
                case NSDanmaku.Model.DanmakuLocation.ReverseScroll:
                    return 6;
                case NSDanmaku.Model.DanmakuLocation.Position:
                    return 7;
                default:
                    return 1;
            }
        }

        private void AppendDanmakuPool(IEnumerable<NSDanmaku.Model.DanmakuModel> additions)
        {
            var pool = DanMuPool == null
                ? new List<NSDanmaku.Model.DanmakuModel>()
                : new List<NSDanmaku.Model.DanmakuModel>(DanMuPool);
            if (additions != null)
            {
                pool.AddRange(additions.Where(item => item != null));
            }

            SetDanmakuPool(pool);
        }

        private void ResetDanmakuTimeline(bool includeCurrentPosition = true)
        {
            ++danmakuDisplayVersion;
            if (danmakuTimeline == null)
            {
                return;
            }

            var position = mediaPlayer?.PlaybackSession.Position.TotalSeconds ?? 0;
            danmakuTimeline.Reset(Math.Max(0, position), includeCurrentPosition);
            mergeDanmakuSecond = -1;
            sended.Clear();
        }

        private bool positionDanmakuPoolReady;

        private void ResetPositionDanmakuPool()
        {
            // 切换视频/退出时同时使尚未完成的后台排序失效。
            ++danmakuPoolVersion;
            positionDanmakuPoolReady = false;
            danmu?.SetPositionDanmakuList(null);
        }

        private void RefreshPositionDanmakuPool()
        {
            if (!positionDanmakuPoolReady || _isExiting) return;
            // M7 按存活区间显示，不受普通弹幕合并/滚动密度限制破坏其排版。
            var pool = (DanMuPool ?? new List<NSDanmaku.Model.DanmakuModel>()).Where(item =>
            {
                if (item == null || item.location != NSDanmaku.Model.DanmakuLocation.Position
                    || !NSDanmaku.Helper.PositionDanmaku.TryParse(item.text, out var definition)) return false;
                return !GetDanmakuBlockType(item, danmakuFilterRules, danmakuLocationMask).HasValue;
            });
            danmu?.SetPositionDanmakuList(pool);
            SyncPositionDanmakuPlayback();
        }

        private void SyncPositionDanmakuPlayback()
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null || _isExiting) return;
            danmu?.SetPositionDanmakuPlayback(
                session.Position.TotalSeconds,
                session.PlaybackState == MediaPlaybackState.Playing,
                session.PlaybackRate,
                LoadDanmu && !ordinaryDanmakuSuppressed
                    && IsDanmakuLocationEnabled(NSDanmaku.Model.DanmakuLocation.Position));
        }

        private void Timer_Date_Tick(object sender, object e)
        {
            // 倍速浮层中的滑块交互不会持续触发页面的 PointerMoved。
            if (!isPlaybackRateFlyoutOpen)
            {
                if (_PointerHideTime >= 50 && !hidePointerFlag)
                {
                    Window.Current.CoreWindow.PointerCursor = null;
                }
                _PointerHideTime++;
            }

            try
            {
                SyncPositionDanmakuPlayback();
                if (mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing && LoadDanmu)
                {
                    var batch = danmakuTimeline?.Advance(
                        mediaPlayer.PlaybackSession.Position.TotalSeconds);
                    if (batch != null)
                    {
                        var renderer = danmu;
                        renderer?.BeginDanmakuBatch();
                        try
                        {
                            foreach (var item in batch.Items)
                            {
                                ShowDanmaku(item);
                            }
                        }
                        finally
                        {
                            renderer?.EndDanmakuBatch();
                        }
                    }
                }

                HandleBiliJumpPosition();
                HandleInteractiveDanmakuPosition();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("显示弹幕失败", LogType.ERROR, ex);
            }
        }

        private async void ShowDanmaku(NSDanmaku.Model.DanmakuModel item)
        {
            // 时间轴仍照常消费，解除接管后不补发游戏期间已过去的弹幕。
            // DanMuPool 不变，M8 的 Player.commentList 继续提供完整数据。
            if (ordinaryDanmakuSuppressed) return;
            if (item == null || GetDanmakuBlockType(item, danmakuFilterRules, danmakuLocationMask).HasValue)
            {
                return;
            }

            int pool;
            int.TryParse(item.pool, out pool);
            // 原版在创建显示对象（触发 added）前按真实时间限流，seek/倍速不重置窗口。
            if (!danmakuDensityFilter.TryAccept(ToDanmakuMode(item.location), pool, DanmuNum,
                danmu?.DanmakuDuration ?? 5, Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency))
            {
                return;
            }

            var scriptControl = scriptDanmakuControl;
            var displayVersion = danmakuDisplayVersion;
            if (scriptControl != null && !await scriptControl.FilterOrdinaryDanmakuAsync(
                ToScriptDanmakuComment(item, danmakuFilterRules, danmakuLocationMask))) return;
            // 异步筛选期间切视频、拖动进度或退出时，不把旧弹幕画进新时间轴。
            if (_isExiting || !LoadDanmu || ordinaryDanmakuSuppressed
                || displayVersion != danmakuDisplayVersion
                || !ReferenceEquals(scriptControl, scriptDanmakuControl)) return;

            var itemSecond = item.time < 0 ? 0 : (int)Math.Floor(item.time);
            if (itemSecond != mergeDanmakuSecond)
            {
                mergeDanmakuSecond = itemSecond;
                sended.Clear();
            }

            if (mergeDanmu)
            {
                if (sended.Contains(item.text + item.location))
                {
                    return;
                }
                sended.Add(item.text + item.location);
            }

            switch (item.location)
            {
                case NSDanmaku.Model.DanmakuLocation.Top:
                    _ = danmu.AddTopDanmu(item, false);
                    break;
                case NSDanmaku.Model.DanmakuLocation.Bottom:
                    _ = danmu.AddBottomDanmu(item, false);
                    break;
                case NSDanmaku.Model.DanmakuLocation.Position:
                    // M7 由独立区间索引和媒体时钟驱动。
                    break;
                case NSDanmaku.Model.DanmakuLocation.ReverseScroll:
                    _ = danmu.AddReverseScrollDanmu(item, false);
                    break;
                default:
                    _ = danmu.AddScrollDanmu(item, false);
                    break;
            }
        }

        private void ClearInteractiveDanmaku()
        {
            interactiveDanmakuLoadVersion++;
            interactiveDanmakuPool = new List<InteractiveDanmakuModel>();
            currentInteractiveDanmaku = null;
            if (interactiveDanmakuControl != null)
            {
                interactiveDanmakuControl.HideItem();
            }
        }

        private void HandleInteractiveDanmakuPosition()
        {
            if (!SettingHelper.Get_AnyInteractiveDanmakuTypeEnabled()
                || !LoadDanmu
                || mediaPlayer == null
                || interactiveDanmakuPool == null
                || interactiveDanmakuPool.Count == 0)
            {
                currentInteractiveDanmaku = null;
                interactiveDanmakuControl?.HideItem();
                return;
            }

            var typeMask = SettingHelper.Get_InteractiveDanmakuTypes();
            var position = mediaPlayer.PlaybackSession.Position;
            var current = interactiveDanmakuPool.FirstOrDefault(item =>
                SettingHelper.Is_InteractiveDanmakuTypeEnabled(typeMask, item.Type)
                && position.TotalMilliseconds >= item.Progress
                && position.TotalMilliseconds < item.Progress + item.Duration);
            if (current == null)
            {
                currentInteractiveDanmaku = null;
                interactiveDanmakuControl.HideItem();
                return;
            }

            if (currentInteractiveDanmaku == null
                || currentInteractiveDanmaku.Key != current.Key)
            {
                currentInteractiveDanmaku = current;
                interactiveDanmakuControl.ShowItem(current);
            }
        }

        //private async void Timer_Tick(object sender, object e)
        //{
        //    await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
        //    {
        //        if (SqlHelper.GetPostIsViewPost(playNow.Mid))
        //        {
        //            SqlHelper.UpdateViewPost(new ViewPostHelperClass() { epId = playNow.Mid, Post = Convert.ToInt32(mediaElement.MediaPlayer.PlaybackSession.Position.TotalSeconds) });
        //        }

        //        //sql.UpdateValue(Cid, Convert.ToInt32(mediaElement.MediaPlayer.PlaybackSession.Position.TotalSeconds));
        //    });
        //}

        #region 弹幕屏蔽
        private string danmakuKeywords;
        private string danmakuUsers;
        private string danmakuExpression;

        private void RefreshDanmakuFilterRules()
        {
            var keywords = SettingHelper.Get_Guanjianzi();
            var users = SettingHelper.Get_Yonghu();
            var expression = SettingHelper.Get_DMZZ();
            if (keywords == danmakuKeywords && users == danmakuUsers && expression == danmakuExpression) return;
            danmakuKeywords = keywords;
            danmakuUsers = users;
            danmakuExpression = expression;
            danmakuFilterRules = new DanmakuFilterRules(keywords, users, expression);
            ++danmakuDisplayVersion;
            SyncScriptDanmakuComments();
            RefreshPositionDanmakuPool();
        }

        private void DanmakuSettings_MapChanged(IObservableMap<string, object> sender, IMapChangedEventArgs<string> args)
        {
            if (_isExiting || (args.CollectionChange != CollectionChange.Reset
                && args.Key != "Guanjianzi" && args.Key != "Yonghu" && args.Key != "DMZZ"
                && args.Key != "DanmakuLocationTypes"
                && args.Key != SettingKeys.DanmakuRenderCompatibilityMode)) return;
            bool renderingOnly = args.CollectionChange != CollectionChange.Reset
                && args.Key == SettingKeys.DanmakuRenderCompatibilityMode;
            bool renderingChanged = args.CollectionChange == CollectionChange.Reset || renderingOnly;
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_isExiting) return;
                if (renderingChanged) ApplyDanmakuRenderCompatibilityMode();
                if (renderingOnly) return;
                RefreshDanmakuFilterRules();
                ApplyDanmakuLocationVisibility();
                RefreshPositionDanmakuPool();
            });
        }

        private static int? GetDanmakuBlockType(NSDanmaku.Model.DanmakuModel item, DanmakuFilterRules rules, int mask)
        {
            int pool;
            int.TryParse(item.pool, out pool);
            var text = item.text;
            if (item.location == NSDanmaku.Model.DanmakuLocation.Position
                && NSDanmaku.Helper.PositionDanmaku.TryParse(text, out var definition)) text = definition.Text;
            return rules.GetBlockType(text, item.sendID, item.source, pool,
                SettingHelper.Is_DanmakuLocationTypeEnabled(mask, item.location));
        }
        #endregion


        //private async void GetPlayUrl(string cid)
        //{
        //    string url = "https://interface.bilibili.com/playurl?_device=uwp&cid=" + cid + "&otype=xml&quality=" + 2 + "&appkey=" + ApiHelper.AndroidKey.Appkey + "&access_key=" + ApiHelper.access_key + "&type=mp4&mid=" + "" + "&_buvid=" + ApiHelper._buvid + "&_hwid=" + ApiHelper._hwid + "&platform=uwp_desktop" + "&ts=" + ApiHelper.GetTimeSpan;
        //    url += "&sign=" + ApiHelper.GetSign(url);
        //    string re = await WebClientClass.GetResults_Phone(new Uri(url));
        //    re = await WebClientClass.GetResults_Phone(new Uri(url));
        //    string playUrl = Regex.Match(re, "<url>(.*?)</url>").Groups[1].Value;
        //    playUrl = playUrl.Replace("<![CDATA[", "");
        //    playUrl = playUrl.Replace("]]>", "");
        //    mediaElement.Source = new Uri(playUrl);
        //}

        bool QuityLoading = false;
        private async void OpenVideo(bool startFromBeginning = false)
        {
            await OpenVideoAsync(playNow, startFromBeginning);
        }

        private void ClearPlaybackSource()
        {
            ReleasePlaybackNetworkMonitor();
            ffmpegDashSource?.CancelPendingReads();
            try
            {
                if (mediaPlayer != null)
                {
                    mediaPlayer.Source = null;
                }
            }
            finally
            {
                DisposeAuxiliaryMediaPlayer();
                ReleaseFFmpegDashSource();
            }
        }

        private void ReleaseFFmpegDashSource()
        {
            var source = ffmpegDashSource;
            ffmpegDashSource = null;
            try
            {
                source?.Dispose();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("释放 FFmpeg DASH 源失败", LogType.ERROR, ex);
            }
        }

        private bool IsPlaybackRequestCurrent(int requestId, PlayerModel item)
        {
            return !_isExiting
                && playbackRequestGate.IsCurrent(requestId)
                && ReferenceEquals(playNow, item);
        }

        private CancellationToken BeginDanmakuLoading()
        {
            CancelDanmakuLoading();
            danmakuLoadCancellation = new CancellationTokenSource();
            return danmakuLoadCancellation.Token;
        }

        private void CancelDanmakuLoading()
        {
            ++danmakuPoolVersion;
            var source = danmakuLoadCancellation;
            danmakuLoadCancellation = null;
            if (source == null)
            {
                return;
            }

            try
            {
                source.Cancel();
            }
            finally
            {
                source.Dispose();
            }
        }

        private async Task<BiliDanmakuLoadResult> LoadDanmakuOrEmptyAsync(
            long aid,
            long cid,
            double durationSeconds = 0,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                return await BiliDanmakuService.LoadInitialAsync(
                    aid,
                    cid,
                    durationSeconds,
                    cancellationToken)
                    ?? new BiliDanmakuLoadResult(
                        new List<NSDanmaku.Model.DanmakuModel>(),
                        false,
                        false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载弹幕失败，继续播放", LogType.ERROR, ex);
                return new BiliDanmakuLoadResult(
                    new List<NSDanmaku.Model.DanmakuModel>(),
                    false,
                    false);
            }
        }

        private async Task<BiliDanmakuLoadResult> LoadCompleteDanmakuOrEmptyAsync(
            long aid,
            long cid,
            double durationSeconds = 0,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                return await BiliDanmakuService.LoadCompleteAsync(
                    aid,
                    cid,
                    durationSeconds,
                    cancellationToken)
                    ?? new BiliDanmakuLoadResult(
                        new List<NSDanmaku.Model.DanmakuModel>(),
                        false,
                        false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载弹幕失败，继续播放", LogType.ERROR, ex);
                return new BiliDanmakuLoadResult(
                    new List<NSDanmaku.Model.DanmakuModel>(),
                    false,
                    false);
            }
        }

        private void ApplyInitialDanmaku(
            BiliDanmakuLoadResult load,
            int requestId,
            PlayerModel item,
            CancellationToken cancellationToken)
        {
            var initial = load?.Items ?? new List<NSDanmaku.Model.DanmakuModel>();
            SetDanmakuPool(initial);
            SetBasDanmakuPool(load?.BasItems);
            SetVideoScriptDanmakuPool(load?.ScriptItems);
            UpdateScriptDanmakuInfo(load);
            if (load?.IsDanmakuClosed == true)
            {
                LogHelper.WriteLog("当前视频已关闭弹幕", LogType.INFO);
                return;
            }

            if (load?.UnsupportedDanmakuCount > 0)
            {
                LogHelper.WriteLog(FormatUnsupportedDanmakuMessage(load), LogType.INFO);
            }

            if (load?.WebLoadPlan != null)
            {
                _ = ApplyDanmakuSupplementWhenReadyAsync(
                    load,
                    requestId,
                    item,
                    cancellationToken);
            }
        }

        private async Task ApplyDanmakuSupplementWhenReadyAsync(
            BiliDanmakuLoadResult initial,
            int requestId,
            PlayerModel item,
            CancellationToken cancellationToken)
        {
            if (item == null || initial == null)
            {
                return;
            }

            try
            {
                var completed = await BiliDanmakuService.LoadSupplementAsync(initial, cancellationToken);
                if (!cancellationToken.IsCancellationRequested
                    && IsPlaybackRequestCurrent(requestId, item))
                {
                    SetDanmakuPool(completed.Items, false);
                    SetBasDanmakuPool(completed.BasItems);
                    SetVideoScriptDanmakuPool(completed.ScriptItems);
                    UpdateScriptDanmakuInfo(completed);
                    //AddLog("后台补齐弹幕完成，共 " + completed.Items.Count + " 条");
                    if (completed.UnsupportedDanmakuCount > 0)
                    {
                        Utils.ShowMessageToast(FormatUnsupportedDanmakuMessage(completed), 3000);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("后台补齐弹幕失败", LogType.ERROR, ex);
            }
        }

        private static string FormatUnsupportedDanmakuMessage(BiliDanmakuLoadResult load)
        {
            var count = load == null ? 0 : load.UnsupportedDanmakuCount;
            if (count <= 0)
            {
                return string.Empty;
            }

            var modes = load.UnsupportedDanmakuModes;
            if (modes == null || modes.Count == 0)
            {
                return "跳过当前渲染器不支持的弹幕: " + count + " 条";
            }

            var details = string.Join(
                ", ",
                modes
                    .OrderBy(item => item.Key)
                    .Select(item => "mode=" + item.Key + ": " + item.Value));
            return "跳过当前渲染器不支持的弹幕: " + count + " 条（" + details + "）";
        }

        private async Task LoadInteractiveDanmakuAsync(PlayerModel item, int requestId = 0)
        {
            ClearInteractiveDanmaku();
            var loadVersion = interactiveDanmakuLoadVersion;
            if (!SettingHelper.Get_AnyInteractiveDanmakuTypeEnabled()
                || item == null
                || item.Mode == PlayMode.Local
                || item.Mode == PlayMode.FormLocal
                || item.Mode == PlayMode.QQ
                || !long.TryParse(item.Aid, out var aid)
                || !long.TryParse(item.Mid, out var cid))
            {
                return;
            }

            try
            {
                LogHelper.WriteLog("读取互动弹幕...", LogType.INFO);
                var result = await InteractiveDanmakuService.LoadAsync(aid, cid);
                if (requestId != 0 && !IsPlaybackRequestCurrent(requestId, item))
                {
                    return;
                }
                if (loadVersion != interactiveDanmakuLoadVersion
                    || !SettingHelper.Get_AnyInteractiveDanmakuTypeEnabled()
                    || !ReferenceEquals(playNow, item))
                {
                    return;
                }

                interactiveDanmakuPool = result ?? new List<InteractiveDanmakuModel>();
                LogHelper.WriteLog("互动弹幕数量: " + interactiveDanmakuPool.Count, LogType.INFO);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("读取互动弹幕失败", LogType.ERROR, ex);
            }
        }

        private string GetPlaybackRequestStrategy()
        {
            if (!SettingHelper.Get_UseDASH())
            {
                return "传统流 + " + LegacyPlayback.BackendName;
            }

            return SettingHelper.Get_ForceVideo()
                ? "DASH + FFmpeg 软解"
                : "DASH + 系统决定";
        }

        private void UpdateSoftwareDecodeInfo(ReturnPlayModel result)
        {
            string status;
            switch (result?.usePlayMode)
            {
                case UsePlayMode.FFmpeg:
                    status = LegacyPlayback.ForceSoftwareDecode ? "请求软解 (FFmpeg)" : "系统决定 (FFmpeg)";
                    break;
                case UsePlayMode.FFmpegDash:
                    status = "软解 (FFmpeg)";
                    break;
                case UsePlayMode.SYEngine:
                    status = LegacyPlayback.ForceSoftwareDecode
                        ? "请求软解 (SYEngine)"
                        : "系统决定 (SYEngine)";
                    break;
                case UsePlayMode.System:
                case UsePlayMode.Dash:
                    status = "系统决定";
                    break;
                default:
                    status = "未知";
                    break;
            }

            txt_fvideo.Text = status;
            LogHelper.WriteLog("软解状态：" + status, LogType.INFO);
        }

        private async Task<bool> ApplyPlaybackSourceAsync(ReturnPlayModel result, int requestId, PlayerModel item)
        {
            if (result == null || !IsPlaybackRequestCurrent(requestId, item) || mediaPlayer == null)
            {
                result?.ffmpegDashSource?.Dispose();
                return false;
            }

            bool ffmpegOwnershipTransferred = false;
            try
            {
                IMediaPlaybackSource source = null;
                IMediaPlaybackSource audioSource = null;
                if (result.usePlayMode == UsePlayMode.System && Uri.TryCreate(result.url, UriKind.Absolute, out Uri uri))
                {
                    source = MediaSource.CreateFromUri(uri);
                }
                else if (result.usePlayMode == UsePlayMode.Dash && result.mediaSource is AdaptiveMediaSource adaptiveSource)
                {
                    source = MediaSource.CreateFromAdaptiveMediaSource(adaptiveSource);
                }
                else if (result.usePlayMode == UsePlayMode.FFmpegDash && result.ffmpegDashSource != null)
                {
                    var videoPlaybackItem = result.ffmpegDashSource.CreateVideoPlaybackItem();
                    var audioPlaybackItem = result.ffmpegDashSource.CreateAudioPlaybackItem();
                    //无音轨投稿只有视频项，audioPlaybackItem 为 null 是正常情况
                    if (videoPlaybackItem != null)
                    {
                        source = videoPlaybackItem;
                        audioSource = audioPlaybackItem;
                    }
                }
                else if (result.playlist != null)
                {
                    source = await result.playlist.CreateMediaSourceAsync(result);
                    if (!IsPlaybackRequestCurrent(requestId, item))
                    {
                        result.ffmpegDashSource?.Dispose();
                        return false;
                    }
                }

                if (source == null || !IsPlaybackRequestCurrent(requestId, item) || mediaPlayer == null)
                {
                    result.ffmpegDashSource?.Dispose();
                    return false;
                }

                txt_site.Text = result.from;
                txt_VideoCodec.Text = string.IsNullOrWhiteSpace(result.videoCodec) ? "未知" : result.videoCodec;
                txt_VideoWidth.Text = result.videoWidth ?? string.Empty;
                txt_VideoHeight.Text = result.videoHeight ?? string.Empty;
                StartPlaybackNetworkMonitor(result);
                if (result.ffmpegDashSource != null)
                {
                    DisposeAuxiliaryMediaPlayer();
                    ReleaseFFmpegDashSource();
                    ffmpegDashSource = result.ffmpegDashSource;
                    ffmpegOwnershipTransferred = true;
                    //没有音轨就不建伴奏播放器，其余同步逻辑都按 mediaPlayer_audio 为 null 处理
                    if (audioSource != null)
                    {
                        mediaPlayer_audio = new MediaPlayer();
                        mediaPlayer_audio.CommandManager.IsEnabled = false;
                        mediaPlayer_audio.Volume = mediaPlayer.Volume;
                        mediaPlayer_audio.PlaybackSession.PlaybackRate = mediaPlayer.PlaybackSession.PlaybackRate;
                        mediaPlayer_audio.Source = audioSource;
                    }
                }
                mediaPlayer.Source = source;
                UpdateSoftwareDecodeInfo(result);
                return true;
            }
            catch
            {
                ReleasePlaybackNetworkMonitor();
                if (ffmpegOwnershipTransferred)
                {
                    ffmpegDashSource?.CancelPendingReads();
                    try
                    {
                        if (mediaPlayer != null)
                        {
                            mediaPlayer.Source = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLog("清理失败的 FFmpeg DASH 播放源失败", LogType.ERROR, ex);
                    }
                    DisposeAuxiliaryMediaPlayer();
                    ReleaseFFmpegDashSource();
                }
                else
                {
                    result.ffmpegDashSource?.Dispose();
                }
                throw;
            }
        }

        private async Task OpenVideoAsync(PlayerModel item, bool startFromBeginning = false)
        {
            if (item == null)
            {
                return;
            }

            var requestId = playbackRequestGate.Begin();
            var danmakuCancellationToken = BeginDanmakuLoading();
            pendingPlaybackRequest = requestId;
            pendingPlaybackRestoreState = startFromBeginning ? PlaybackRestoreState.ForContentChange() : null;
            mediaPlayer?.Pause();
            ClearPlaybackSource();
            ClearBasDanmaku();
            ResetPositionDanmakuPool();
            ClearScriptDanmaku();
            txt_VideoCodec.Text = "未知";
            string playbackErrorMessage = null;
            try
            {
                if (gv_play.Items.Count == 0 || gv_play.Items.Count == 1)
                {
                    MTC.ShowPlayListBtn = item.isInteraction;
                    MTC.ShowNextButton = false;
                    MTC.ShowPreviousButton = false;
                }
                else
                {
                    MTC.ShowPlayListBtn = true;
                    MTC.ShowPreviousButton = true;
                    MTC.ShowNextButton = true;
                    if (gv_play.SelectedIndex == 0)
                    {
                        MTC.ShowPreviousButton = false;
                    }
                    if (gv_play.SelectedIndex == gv_play.Items.Count - 1)
                    {
                        MTC.ShowNextButton = false;
                    }
                }

                LastPost = 0;
                btn_ViewPost.Visibility = Visibility.Collapsed;
                ClearBiliJumpAds();
                ClearSubTitle();
                ClearInteractiveDanmaku();
                MTC.ClearLog();
                MTC.VideoTitle = item.Title + " - " + item.VideoTitle;
                MTC.ShowSendDanmuBtn = true;
                MTC.ShowDanmakuBtn = Visibility.Visible;
                cb_Quity.Visibility = Visibility.Visible;
                pr.Text = "正在初始化播放器...";
                AddLog("正在初始化播放器...");
                if (!await LoadQualities(item, requestId))
                {
                    return;
                }
                AddLog("强制软解视频：" + SettingHelper.Get_ForceVideo());
                LogHelper.WriteLog("请求策略：" + GetPlaybackRequestStrategy(), LogType.INFO);
                cb_Quity.IsEnabled = true;
                var quality = (cb_Quity.SelectedItem as QualityModel)?.qn ?? 64;
                switch (item.Mode)
                {
                    case PlayMode.Bangumi:
                    case PlayMode.Movie:
                    case PlayMode.VipBangumi:
                        pr.Text = "正在加载视频...";
                        AddLog("开始填充弹幕...");
                        var bangumiDanmakuTask = LoadDanmakuOrEmptyAsync(
                            Convert.ToInt64(item.Aid),
                            Convert.ToInt64(item.Mid),
                            item.Duration,
                            danmakuCancellationToken);
                        AddLog(string.Format("开始读取视频{0}-{1}-{2}...", "anime", item.banId, item.Mid));
                        var bangumiSourceTask = PlayurlHelper.GetBangumiUrl(item, quality);
                        await Task.WhenAll(bangumiDanmakuTask, bangumiSourceTask);
                        var ban = bangumiSourceTask.Result;
                        if (!IsPlaybackRequestCurrent(requestId, item))
                        {
                            ban?.ffmpegDashSource?.Dispose();
                            return;
                        }
                        ApplyInitialDanmaku(
                            bangumiDanmakuTask.Result,
                            requestId,
                            item,
                            danmakuCancellationToken);
                        if (!await ApplyPlaybackSourceAsync(ban, requestId, item))
                        {
                            playbackErrorMessage = ban?.errorMessage;
                            throw new InvalidOperationException("番剧播放源无效");
                        }
                        if (ban.from == "server")
                        {
                            Utils.ShowMessageToast("当前视频可能非哔哩哔哩提供，请勿轻信视频内广告", 5000);
                        }
                        AddLog("播放器类型:" + ban.usePlayMode.ToString());
                        break;
                    case PlayMode.Video:
                        pr.Text = "正在加载视频...";
                        AddLog("开始填充弹幕...");
                        var videoDanmakuTask = LoadDanmakuOrEmptyAsync(
                            Convert.ToInt64(item.Aid),
                            Convert.ToInt64(item.Mid),
                            item.Duration,
                            danmakuCancellationToken);
                        AddLog(string.Format("开始读取视频{0}-{1}-{2}...", "video", item.Aid, item.Mid));
                        var videoSourceTask = PlayurlHelper.GetVideoUrl(item.Aid, item.Mid, quality);
                        await Task.WhenAll(videoDanmakuTask, videoSourceTask);
                        var videoSource = videoSourceTask.Result;
                        if (!IsPlaybackRequestCurrent(requestId, item))
                        {
                            videoSource?.ffmpegDashSource?.Dispose();
                            return;
                        }
                        ApplyInitialDanmaku(
                            videoDanmakuTask.Result,
                            requestId,
                            item,
                            danmakuCancellationToken);
                        if (!await ApplyPlaybackSourceAsync(videoSource, requestId, item))
                        {
                            playbackErrorMessage = videoSource?.errorMessage;
                            throw new InvalidOperationException("视频播放源无效");
                        }
                        break;
                    case PlayMode.QQ:
                        AddLog("不支持播放的源:腾讯");
                        break;
                    case PlayMode.Sohu:
                        pr.Text = "正在加载视频...";
                        AddLog("开始填充弹幕...");
                        var sohuDanmakuTask = LoadDanmakuOrEmptyAsync(
                            Convert.ToInt64(item.Aid),
                            Convert.ToInt64(item.Mid),
                            item.Duration,
                            danmakuCancellationToken);
                        AddLog(string.Format("开始读取视频{0}-{1}...", "sohu", item.Mid));
                        var sohuSourceTask = PlayurlHelper.GetSoHuPlayInfo(item.rich_vid, cb_Quity.SelectedIndex + 1);
                        await Task.WhenAll(sohuDanmakuTask, sohuSourceTask);
                        if (!IsPlaybackRequestCurrent(requestId, item)) return;
                        ApplyInitialDanmaku(
                            sohuDanmakuTask.Result,
                            requestId,
                            item,
                            danmakuCancellationToken);
                        mediaPlayer.Source = MediaSource.CreateFromUri(new Uri(sohuSourceTask.Result));
                        txt_site.Text = "sohu";
                        UpdateSoftwareDecodeInfo(new ReturnPlayModel { usePlayMode = UsePlayMode.System });
                        break;
                    case PlayMode.Local:
                        pr.Text = "加载视频中...";
                        MTC.ShowShareBtn = Visibility.Collapsed;
                        MTC.ShowCoinsBtn = Visibility.Collapsed;
                        cb_Quity.Visibility = Visibility.Collapsed;
                        await PlayLocal(item, requestId);
                        if (!IsPlaybackRequestCurrent(requestId, item)) return;
                        txt_site.Text = "本地";
                        UpdateSoftwareDecodeInfo(new ReturnPlayModel { usePlayMode = UsePlayMode.System });
                        break;
                    case PlayMode.FormLocal:
                        pr.Text = "加载视频中...";
                        AddLog("读取本地视频...");
                        MTC.ShowSendDanmuBtn = false;

                        MTC.ShowDanmakuBtn = Visibility.Collapsed;
                        cb_Quity.Visibility = Visibility.Collapsed;
                        txt_site.Text = "本地";
                        await PlayFromLocal(item, requestId);
                        if (!IsPlaybackRequestCurrent(requestId, item)) return;
                        UpdateSoftwareDecodeInfo(new ReturnPlayModel { usePlayMode = UsePlayMode.System });
                        break;
                    default:
                        break;
                }

                await LoadInteractiveDanmakuAsync(item, requestId);
                if (!IsPlaybackRequestCurrent(requestId, item))
                {
                    return;
                }

                if (item.Mode != PlayMode.Local && item.Mode != PlayMode.FormLocal)
                {
                    AddLog("读取是否包含字幕");
                    var hasSub = await PlayurlHelper.GetHasSubTitle(item.Aid, item.Mid);
                    if (!IsPlaybackRequestCurrent(requestId, item)) return;
                    LaodSubTitleMenu(hasSub);
                    if (IsBiliJumpVideo(item))
                    {
                        _ = LoadBiliJumpAdsAsync(item, requestId, hasSub);
                    }
                }

                AddLog("准备开始播放...");
                MTC.HideLog();
                MTC.timer2.Start();
                await ReportHistory(item, 0);
            }
            catch (Exception ex)
            {
                if (!IsPlaybackRequestCurrent(requestId, item))
                {
                    return;
                }
                AddLog("视频播放失败了" + ex.HResult);
                LogHelper.WriteLog("读取播放地址失败", LogType.ERROR, ex);
                var message = string.IsNullOrWhiteSpace(playbackErrorMessage)
                    ? "无法读取到播放地址 ＞﹏＜ \r\n请尝试登录、更换清晰度、开通大会员后再试"
                    : playbackErrorMessage;
                await new MessageDialog(message).ShowAsync();
            }
        }

        private void LaodSubTitleMenu(HasSubtitleModel hasSub)
        {
            if (hasSub.subtitles != null && hasSub.subtitles.Count != 0)
            {
                AddLog($"该视频包含了{hasSub.subtitles.Count}个字幕文件");
                var menu = new MenuFlyout();


                foreach (var item in hasSub.subtitles)
                {
                    ToggleMenuFlyoutItem menuitem = new ToggleMenuFlyoutItem() { Text = item.lan_doc, Tag = item.subtitle_url };
                    menuitem.Click += Menuitem_Click;
                    menu.Items.Add(menuitem);
                }
                ToggleMenuFlyoutItem noneItem = new ToggleMenuFlyoutItem() { Text = "无" };
                noneItem.Click += Menuitem_Click;
                menu.Items.Add(noneItem);
                (menu.Items.LastOrDefault() as ToggleMenuFlyoutItem).IsChecked = true;
                //SetSubTitle((menu.Items[0] as ToggleMenuFlyoutItem).Tag.ToString());
                MTC.CCSelectFlyout = menu;
            }
            else
            {
                AddLog("该视频没有字幕文件");
                var menu = new MenuFlyout();
                menu.Items.Add(new ToggleMenuFlyoutItem() { Text = "无", IsChecked = true });
                MTC.CCSelectFlyout = menu;
            }


        }
        /// <summary>
        /// 字幕文件
        /// </summary>
        SubtitleModel subtitles;
        /// <summary>
        /// 字幕Timer
        /// </summary>
        DispatcherTimer subtitleTimer;
        PlaybackTimelineIndex<SubtitleItemModel> subtitleTimeline;
        /// <summary>
        /// 选择字幕
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        private void Menuitem_Click(object sender, RoutedEventArgs e)
        {

            foreach (ToggleMenuFlyoutItem item in (MTC.CCSelectFlyout as MenuFlyout).Items)
            {
                item.IsChecked = false;
            }
            var menuitem = (sender as ToggleMenuFlyoutItem);
            if (menuitem.Text == "无")
            {
                ClearSubTitle();
            }
            else
            {
                SetSubTitle(menuitem.Tag.ToString());
            }
            menuitem.IsChecked = true;
        }
        /// <summary>
        /// 设置字幕文件
        /// </summary>
        /// <param name="url"></param>
        private async void SetSubTitle(string url)
        {
            var loadVersion = ++subtitleLoadVersion;
            StopSubtitleTimer();
            subtitles = null;
            try
            {
                var loadedSubtitles = await PlayurlHelper.GetSubtitle(url);
                if (loadVersion != subtitleLoadVersion)
                {
                    return;
                }

                if (loadedSubtitles?.body != null)
                {
                    loadedSubtitles.body = loadedSubtitles.body.OrderBy(x => x.from).ToList();
                    subtitles = loadedSubtitles;
                    subtitleTimeline = new PlaybackTimelineIndex<SubtitleItemModel>(loadedSubtitles.body, x => x.from, x => x.to);
                    subtitleTimer = new DispatcherTimer();
                    subtitleTimer.Interval = TimeSpan.FromMilliseconds(100);
                    subtitleTimer.Tick += SubtitleTimer_Tick;
                    subtitleTimer.Start();
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载字幕失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("加载字幕失败了");
            }
        }

        private void SubtitleTimer_Tick(object sender, object e)
        {
            if (mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
            {
                var body = subtitles?.body;
                if (body == null || body.Count == 0) return;
                var time = mediaPlayer.PlaybackSession.Position.TotalSeconds;
                var current = subtitleTimeline?.Find(time);
                if (current != null)
                {
                    if (current.content != MTC.GetSubtitle())
                    {
                        MTC.ShowSubtitle();
                        MTC.SetSubtitle(current.content);
                    }
                }
                else
                {
                    MTC.HideSubtitle();
                }
            }
        }

        private void ClearSubTitle()
        {
            subtitleLoadVersion++;
            StopSubtitleTimer();
            subtitleTimeline = null;
            MTC.HideSubtitle();
            subtitles = null;
        }

        private void StopSubtitleTimer()
        {
            if (subtitleTimer != null)
            {
                subtitleTimer.Stop();
                subtitleTimer.Tick -= SubtitleTimer_Tick;
                subtitleTimer = null;
            }
        }

        private static bool IsBiliJumpVideo(PlayerModel item)
        {
            return item != null
                && item.Mode == PlayMode.Video
                && item.banInfo == null
                && string.IsNullOrWhiteSpace(item.banId);
        }

        private double GetBiliJumpVideoDuration(PlayerModel item)
        {
            var duration = item?.Duration ?? 0;
            if (duration <= 0)
            {
                duration = mediaPlayer?.PlaybackSession.NaturalDuration.TotalSeconds ?? 0;
            }

            return double.IsNaN(duration) || double.IsInfinity(duration)
                ? 0
                : Math.Max(0, duration);
        }

        private bool IsBiliJumpDurationEligible(PlayerModel item)
        {
            return GetBiliJumpVideoDuration(item) > BiliJumpMinimumDurationSeconds;
        }

        private async Task<int?> LoadBiliJumpOwnerFansAsync(string aid)
        {
            if (string.IsNullOrWhiteSpace(aid))
            {
                return null;
            }

            try
            {
                LogHelper.WriteLog("读取UP主粉丝数...", LogType.INFO);
                var response = await new VideoAPI().Detail(aid, false).Request();
                if (response == null || !response.status)
                {
                    return null;
                }

                var detail = await response.GetJson<ApiDataModel<VideoDetailModel>>();
                return detail?.success == true ? detail.data?.owner_ext?.fans : null;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("读取UP主粉丝数失败", LogType.ERROR, ex);
                return null;
            }
        }

        private async Task LoadBiliJumpAdsAsync(PlayerModel item, int requestId, HasSubtitleModel hasSub)
        {
            if (!IsBiliJumpVideo(item)
                || !SettingHelper.Get_BiliJumpAiEnabled())
            {
                return;
            }

            var duration = GetBiliJumpVideoDuration(item);
            if (duration <= BiliJumpMinimumDurationSeconds)
            {
                ClearBiliJumpAds();
                UpdateBiliJumpInfo(
                    duration > 0
                        ? "未识别：视频时长不超过 2 分 30 秒"
                        : "未识别：无法获取视频时长",
                    null);
                return;
            }

            var loadVersion = ++biliJumpLoadVersion;
            try
            {
                var minFans = SettingHelper.Get_BiliJumpAiMinFans();
                if (minFans > 0)
                {
                    var ownerFans = item.OwnerFans;
                    if (!ownerFans.HasValue)
                    {
                        ownerFans = await LoadBiliJumpOwnerFansAsync(item.Aid);
                        if (!IsPlaybackRequestCurrent(requestId, item) || loadVersion != biliJumpLoadVersion)
                        {
                            return;
                        }

                        if (ownerFans.HasValue)
                        {
                            item.OwnerFans = ownerFans;
                        }
                    }

                    if (!ownerFans.HasValue)
                    {
                        UpdateBiliJumpInfo("未识别：无法获取UP主粉丝数", null);
                        return;
                    }

                    var minFansCount = (long)minFans * 10000L;
                    if (ownerFans.Value < minFansCount)
                    {
                        UpdateBiliJumpInfo($"未识别：UP主粉丝数低于 {minFans} 万阈值", null);
                        return;
                    }
                }

                UpdateBiliJumpInfo("识别中...", null);
                var result = await BiliJumpAiService.RecognizeAsync(
                    item.Aid,
                    item.Mid,
                    item.VideoTitle,
                    duration,
                    hasSub);

                if (!IsPlaybackRequestCurrent(requestId, item) || loadVersion != biliJumpLoadVersion)
                {
                    return;
                }

                if (!result.success || result.data == null)
                {
                    UpdateBiliJumpInfo("识别失败：" + (result.message ?? "未知错误"), null);
                    return;
                }

                biliJumpAds = BiliJumpAiParser.NormalizeSegments(result.data.ads, duration);
                biliJumpCurrentAd = null;
                biliJumpLastNotifiedKey = null;
                biliJumpLastHandledKey = null;
                menuitem_BiliJumpSkipCurrent.IsEnabled = false;
                var source = (result.message ?? string.Empty).IndexOf("缓存", StringComparison.Ordinal) >= 0
                    ? "公共缓存"
                    : "AI 实时识别";
                UpdateBiliJumpInfo(
                    biliJumpAds.Count == 0
                        ? $"AI识别来源：{source}，未识别到植入广告"
                        : $"AI识别来源：{source}，识别到 {biliJumpAds.Count} 个植入广告",
                    biliJumpAds);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载 BiliJump AI 结果失败", LogType.ERROR, ex);
                if (IsPlaybackRequestCurrent(requestId, item) && loadVersion == biliJumpLoadVersion)
                {
                    UpdateBiliJumpInfo("识别失败", null);
                }
            }
        }

        private void UpdateBiliJumpInfo(string status, IEnumerable<BiliJumpAdSegment> segments)
        {
            if (panel_BiliJumpInfo != null)
            {
                panel_BiliJumpInfo.Visibility = string.Equals(status, "未识别", StringComparison.Ordinal)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            if (txt_BiliJumpStatus != null)
            {
                txt_BiliJumpStatus.Text = status ?? string.Empty;
            }

            if (list_BiliJumpAds != null)
            {
                list_BiliJumpAds.ItemsSource = segments == null
                    ? null
                    : segments.Select(FormatBiliJumpAd).ToList();
            }
        }

        private static string FormatBiliJumpAd(BiliJumpAdSegment segment)
        {
            var start = FormatBiliJumpTime(segment.start_time);
            var end = FormatBiliJumpTime(segment.end_time);
            var text = $"{start} - {end}";
            if (!string.IsNullOrWhiteSpace(segment.product_name))
            {
                text += " " + segment.product_name;
            }
            if (!string.IsNullOrWhiteSpace(segment.ad_content))
            {
                text += ": " + segment.ad_content;
            }
            return text;
        }

        private static string FormatBiliJumpTime(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return time.TotalHours >= 1
                ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
                : $"{time.Minutes:00}:{time.Seconds:00}";
        }

        private void HandleBiliJumpPosition()
        {
            if (!IsBiliJumpVideo(playNow)
                || !SettingHelper.Get_BiliJumpAiEnabled()
                || !IsBiliJumpDurationEligible(playNow)
                || mediaPlayer?.PlaybackSession.PlaybackState != MediaPlaybackState.Playing
                || biliJumpAds == null
                || biliJumpAds.Count == 0)
            {
                menuitem_BiliJumpSkipCurrent.IsEnabled = false;
                biliJumpCurrentAd = null;
                return;
            }

            var position = mediaPlayer.PlaybackSession.Position.TotalSeconds;
            var current = biliJumpAds.FirstOrDefault(x => position >= x.start_time && position < x.end_time);
            biliJumpCurrentAd = current;
            menuitem_BiliJumpSkipCurrent.IsEnabled = current != null;
            if (current == null)
            {
                biliJumpLastHandledKey = null;
                return;
            }

            var key = GetBiliJumpAdKey(current);
            if (SettingHelper.Get_BiliJumpAiAutoJump())
            {
                if (biliJumpLastHandledKey == key)
                {
                    return;
                }

                biliJumpLastHandledKey = key;
                mediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(current.end_time);
                menuitem_BiliJumpSkipCurrent.IsEnabled = false;
                Utils.ShowMessageToast("已自动跳过广告", 3000);
                return;
            }

            if (biliJumpLastNotifiedKey != key)
            {
                biliJumpLastNotifiedKey = key;
                Utils.ShowMessageToast("识别到植入广告，可在播放器更多菜单中跳过", 3000);
            }
        }

        private void SkipCurrentBiliJumpAd()
        {
            if (!IsBiliJumpVideo(playNow)
                || !IsBiliJumpDurationEligible(playNow)
                || biliJumpCurrentAd == null
                || mediaPlayer == null)
            {
                return;
            }

            biliJumpLastHandledKey = GetBiliJumpAdKey(biliJumpCurrentAd);
            mediaPlayer.PlaybackSession.Position = TimeSpan.FromSeconds(biliJumpCurrentAd.end_time);
            menuitem_BiliJumpSkipCurrent.IsEnabled = false;
            Utils.ShowMessageToast("已跳过植入广告", 2000);
        }

        private static string GetBiliJumpAdKey(BiliJumpAdSegment segment)
        {
            return segment.start_time.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                + "-"
                + segment.end_time.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        }

        private void ClearBiliJumpAds()
        {
            biliJumpLoadVersion++;
            biliJumpAds.Clear();
            biliJumpCurrentAd = null;
            biliJumpLastNotifiedKey = null;
            biliJumpLastHandledKey = null;
            UpdateBiliJumpInfo("未识别", null);
            if (menuitem_BiliJumpSkipCurrent != null)
            {
                menuitem_BiliJumpSkipCurrent.IsEnabled = false;
            }
        }

        private void menuitem_BiliJumpSkipCurrent_Click(object sender, RoutedEventArgs e)
        {
            SkipCurrentBiliJumpAd();
        }


        private async Task ChangeQualityAsync(PlayerModel item, int quality, PlaybackRestoreState restoreState)
        {
            if (item == null)
            {
                return;
            }

            var requestId = playbackRequestGate.Begin();
            pendingPlaybackRequest = requestId;
            pendingPlaybackRestoreState = restoreState;
            ReturnPlayModel result = null;
            try
            {
                mediaPlayer?.Pause();
                ClearPlaybackSource();
                txt_VideoCodec.Text = "未知";

                switch (item.Mode)
                {
                    case PlayMode.Bangumi:
                    case PlayMode.Movie:
                    case PlayMode.VipBangumi:
                        result = await PlayurlHelper.GetBangumiUrl(item, quality);
                        break;
                    case PlayMode.Video:
                        result = await PlayurlHelper.GetVideoUrl(item.Aid, item.Mid, quality);
                        break;
                    case PlayMode.Sohu:
                        var sohuUrl = await PlayurlHelper.GetSoHuPlayInfo(item.rich_vid, cb_Quity.SelectedIndex + 1);
                        if (IsPlaybackRequestCurrent(requestId, item) && Uri.TryCreate(sohuUrl, UriKind.Absolute, out Uri uri))
                        {
                            mediaPlayer.Source = MediaSource.CreateFromUri(uri);
                            txt_site.Text = "sohu";
                            UpdateSoftwareDecodeInfo(new ReturnPlayModel { usePlayMode = UsePlayMode.System });
                            return;
                        }
                        break;
                    default:
                        pendingPlaybackRestoreState = null;
                        return;
                }

                if (!await ApplyPlaybackSourceAsync(result, requestId, item))
                {
                    throw new InvalidOperationException("清晰度对应的播放源无效");
                }
            }
            catch (Exception ex)
            {
                if (IsPlaybackRequestCurrent(requestId, item))
                {
                    pendingPlaybackRestoreState = null;
                    LogHelper.WriteLog("更换清晰度失败", LogType.ERROR, ex);
                    Utils.ShowMessageToast(string.IsNullOrWhiteSpace(result?.errorMessage)
                        ? "更换清晰度失败，无法读取播放地址"
                        : result.errorMessage);
                }
            }
            MTC.HideLog();
        }

        /// <summary>
        /// 读取清晰度
        /// </summary>
        private async Task<bool> LoadQualities(PlayerModel item, int requestId)
        {
            AddLog("正在获取视频清晰度");
            QuityLoading = true;
            List<QualityModel> qualities;
            switch (item.Mode)
            {
                case PlayMode.Bangumi:
                case PlayMode.Movie:
                case PlayMode.VipBangumi:
                    qualities = await PlayurlHelper.GetAnimeQualities(item);
                    break;
                case PlayMode.Video:
                    qualities = await PlayurlHelper.GetVideoQualities(item);
                    break;
                case PlayMode.QQ:
                    qualities = new List<QualityModel>() { new QualityModel() { description = "默认", qn = 64 } };
                    AddLog("不支持的播放源:腾讯");
                    break;
                case PlayMode.Sohu:
                    qualities = PlayurlHelper.GetDefaultQualities();
                    break;
                default:
                    qualities = new List<QualityModel>() { new QualityModel() { description = "默认", qn = 64 } };
                    break;
            }

            if (!IsPlaybackRequestCurrent(requestId, item))
            {
                QuityLoading = false;
                return false;
            }

            if (qualities == null || qualities.Count == 0)
            {
                qualities = PlayurlHelper.GetDefaultQualities();
            }
            cb_Quity.ItemsSource = qualities;
            var settingq = SettingHelper.Get_NewQuality();
            var selected = qualities.FirstOrDefault(x => x.qn == settingq);
            if (selected != null)
            {
                cb_Quity.SelectedItem = selected;
            }
            else
            {
                cb_Quity.SelectedIndex = cb_Quity.Items.Count - 1;
            }
            QuityLoading = false;
            return true;
        }

        private void AddLog(string msg)
        {
            MTC.AddLog(msg);
            //txt_log.Text += string.Format("[{0}]{1}\r\n",DateTime.Now.ToString("HH:mm:ss"),msg);
        }


        private async Task PlayFromLocal(PlayerModel item, int requestId)
        {
            var file = item.Parameter as StorageFile;
            if (file == null)
            {
                throw new FileNotFoundException("未找到本地视频文件");
            }

            IRandomAccessStream readStream = await file.OpenAsync(FileAccessMode.Read);
            if (IsPlaybackRequestCurrent(requestId, item) && mediaPlayer != null)
            {
                mediaPlayer.Source = MediaSource.CreateFromStream(readStream, file.ContentType);
            }
        }
        private async Task PlayLocal(PlayerModel item, int requestId)
        {
            AddLog("开始读取本地视频...");
            StorageFolder f = await StorageFolder.GetFolderFromPathAsync(item.Path);
            var ls = await f.GetFilesAsync();
            if (!IsPlaybackRequestCurrent(requestId, item)) return;
            var danmakuFile = ls.FirstOrDefault(x => x.FileType == ".xml");
            if (danmakuFile != null)
            {
                pr.Text = "正在加载弹幕...";
                AddLog("填充弹幕中...");
                var pool = await danmakuParse.ParseBiliBili(danmakuFile);
                if (!IsPlaybackRequestCurrent(requestId, item)) return;
                SetDanmakuPool(pool);
            }
            var video = ls.FirstOrDefault(x => x.Name == "video.m4s");
            if (video != null)
            {
                var audio = ls.FirstOrDefault(x => x.Name == "audio.m4s");
                if (audio != null && mediaPlayer_audio == null)
                {
                    mediaPlayer_audio = new MediaPlayer();
                    mediaPlayer_audio.CommandManager.IsEnabled = false;
                    mediaPlayer_audio.Volume = mediaPlayer.Volume;
                    mediaPlayer_audio.Source = MediaSource.CreateFromStream(await audio.OpenReadAsync(), audio.ContentType);
                }
                var videoStream = await video.OpenReadAsync();
                if (!IsPlaybackRequestCurrent(requestId, item) || mediaPlayer == null) return;
                mediaPlayer.Source = MediaSource.CreateFromStream(videoStream, video.ContentType);
            }
            else
            {
                var paths = ls.Where(x => x.FileType == ".mp4" || x.FileType == ".flv").Select(x => x.Path).ToList();
                if (paths.Count == 0)
                {
                    throw new FileNotFoundException("下载目录中没有可播放的视频文件");
                }
                if (paths.Count == 1)
                {
                    var file = await StorageFile.GetFileFromPathAsync(paths[0]);
                    var stream = await file.OpenReadAsync();
                    if (!IsPlaybackRequestCurrent(requestId, item) || mediaPlayer == null) return;
                    mediaPlayer.Source = MediaSource.CreateFromStream(stream, file.ContentType);
                }
                else
                {
                    var s = await PlayLocalVideo(paths);
                    if (!IsPlaybackRequestCurrent(requestId, item) || mediaPlayer == null) return;
                    mediaPlayer.Source = MediaSource.CreateFromMediaStreamSource(s);
                }
            }
            MTC.HideLog();
            //playNow.Path
        }

        private async Task<MediaStreamSource> PlayLocalVideo(List<string> paths)
        {
            MediaComposition composition = new MediaComposition();
            foreach (var item in paths)
            {
                var file = await StorageFile.GetFileFromPathAsync(item);
                var clip = await MediaClip.CreateFromFileAsync(file);
                composition.Clips.Add(clip);
            }
            return composition.GenerateMediaStreamSource();
        }




        private void btn_Back_Click(object sender, RoutedEventArgs e)
        {
            //if (this.Frame.CanGoBack)
            //{
            //    mediaElement.Stop();
            //    this.Frame.GoBack();
            //}
        }

        private void btn_Play_Click(object sender, RoutedEventArgs e)
        {
            mediaElement.MediaPlayer.Play();

        }

        private void btn_Pause_Click(object sender, RoutedEventArgs e)
        {
            if (mediaElement.MediaPlayer.PlaybackSession.CanPause)
            {
                mediaElement.MediaPlayer.Pause();
            }
        }




        #region 手势操作
        double ssValue = 0;
        bool ManipulatingBrightness = false;

        private void Grid_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            e.Handled = true;
            if (isPlaybackLocked) return;
            //progress.Visibility = Visibility.Visible;
            if (e.Delta.Translation.Y == 0)
            {
                if (MTC.Video360)
                {
                    mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(e.Delta.Translation.X > 0 ? -.01f : .01f, 0, 0);
                }
                else
                {
                    HandleSlideProgressDelta(e.Delta.Translation.X);
                }

            }
            else
            {
                if (MTC.Video360)
                {
                    mediaPlayer.PlaybackSession.SphericalVideoProjection.ViewOrientation *= Quaternion.CreateFromYawPitchRoll(0, 0, e.Delta.Translation.Y > 0 ? -.01f : .01f);
                }
                else
                {
                    if (ManipulatingBrightness)
                        HandleSlideBrightnessDelta(e.Delta.Translation.Y);
                    else
                        HandleSlideVolumeDelta(e.Delta.Translation.Y);
                }
            }
        }

        private void HandleSlideProgressDelta(double delta)
        {
            var playbackState = mediaElement.MediaPlayer.PlaybackSession.PlaybackState;
            if (playbackState != MediaPlaybackState.Playing && playbackState != MediaPlaybackState.Paused)
                return;

            if (delta > 0)
            {
                double dd = delta / this.ActualWidth;
                double d = dd * 90;
                ssValue += d;
                //slider.Value += d;
            }
            else
            {
                double dd = Math.Abs(delta) / this.ActualWidth;
                double d = dd * 90;
                ssValue -= d;
                //slider.Value -= d;
            }
            TimeSpan ts = mediaElement.MediaPlayer.PlaybackSession.Position;
            ts = ts.Add(TimeSpan.FromSeconds(ssValue));

            if (ts < TimeSpan.Zero)
                ts = TimeSpan.Zero;
            else if (ts > mediaElement.MediaPlayer.PlaybackSession.NaturalDuration)
                ts = mediaElement.MediaPlayer.PlaybackSession.NaturalDuration;
            //txt_Post.Text = ts.Hours.ToString("00") + ":" + ts.Minutes.ToString("00") + ":" + ts.Seconds.ToString("00") + "/" + mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Hours.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Minutes.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Seconds.ToString("00");

            txt_SSPosition.Text = ts.Hours.ToString("00") + ":" + ts.Minutes.ToString("00") + ":" + ts.Seconds.ToString("00");
            //Utils.ShowMessageToast(ts.Hours.ToString("00") + ":" + ts.Minutes.ToString("00") + ":" + ts.Seconds.ToString("00"), 3000);
        }

        private void HandleSlideVolumeDelta(double delta)
        {
            if (delta > 0)
            {
                double dd = delta / (this.ActualHeight * 0.8);

                //slider_V.Value -= d;
                var volume = mediaElement.MediaPlayer.Volume - dd;
                SetVolume(volume);

            }
            else
            {
                double dd = Math.Abs(delta) / (this.ActualHeight * 0.8);
                var volume = mediaElement.MediaPlayer.Volume + dd;
                SetVolume(volume);
                //slider_V.Value += d;
            }
            txt_SSPosition.Text = "音量:" + mediaElement.MediaPlayer.Volume.ToString("P");
            //Utils.ShowMessageToast("音量:" +  mediaElement.MediaPlayer.Volume.ToString("P"), 3000);
        }

        private void HandleSlideBrightnessDelta(double delta)
        {
            double dd = Math.Abs(delta) / (this.ActualHeight * 0.8);
            if (delta > 0)
            {
                Brightness = Math.Min(Brightness + dd, 1);
            }
            else
            {
                Brightness = Math.Max(Brightness - dd, 0);
            }
            txt_SSPosition.Text = "亮度:" + Math.Abs(Brightness - 1).ToString("P");
        }

        private void Grid_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            e.Handled = true;
            if (isPlaybackLocked) return;

            if (ssValue != 0)
            {
                var session = mediaElement.MediaPlayer.PlaybackSession;
                session.Position = PlaybackPosition.Clamp(
                    session.Position.Add(TimeSpan.FromSeconds(ssValue)),
                    session.NaturalDuration);
            }
            ssPositionShadow.Visibility = Visibility.Collapsed;
        }

        private void MTC_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            e.Handled = true;
            if (isPlaybackLocked) return;
            ssValue = 0;
            txt_SSPosition.Text = "";
            ssPositionShadow.Visibility = Visibility.Visible;

            if (e.Position.X < this.ActualWidth / 2)
                ManipulatingBrightness = true;
            else
                ManipulatingBrightness = false;
        }
        #endregion

        private bool updatingPlaySelection;

        private void gv_play_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!updatingPlaySelection && gv_play.SelectedItem is PlayerModel selectedItem)
            {
                SelectVideo(selectedItem);
            }
        }

        private void gv_play_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            while (source != null && source != gv_play && !(source is ListViewItem))
            {
                source = VisualTreeHelper.GetParent(source);
            }
            if (source is ListViewItem container && container.Content is PlayerModel item)
            {
                e.Handled = true;
                SelectVideo(item, true);
            }
        }

        private void SelectVideo(PlayerModel item, bool startFromBeginning = false)
        {
            if (_isExiting || item == null)
            {
                return;
            }

            var previousItem = playNow;
            if (previousItem != null && !ReferenceEquals(previousItem, item))
            {
                var progressValue = mediaPlayer == null
                    ? 0
                    : Convert.ToInt32(mediaPlayer.PlaybackSession.Position.TotalSeconds);
                _ = ReportHistory(previousItem, progressValue);
            }

            playNow = item;
            updatingPlaySelection = true;
            try
            {
                gv_play.SelectedItem = item;
            }
            finally
            {
                updatingPlaySelection = false;
            }

            cb_Quity.ItemsSource = null;
            OpenVideo(startFromBeginning);
        }

        private void btn_Select_Click(object sender, RoutedEventArgs e)
        {

            gv_play.Visibility = Visibility.Visible;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_Setting.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Collapsed;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Collapsed;
            sp_View.IsPaneOpen = true;
        }



        private void cb_Quity_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {

            if (!QuityLoading && cb_Quity.SelectedItem != null)
            {
                var item = playNow;
                var position = mediaPlayer?.PlaybackSession.Position ?? TimeSpan.Zero;
                var shouldPlay = mediaPlayer?.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
                var quality = (cb_Quity.SelectedItem as QualityModel).qn;
                UpdateLocalHistory(item, Convert.ToInt32(position.TotalSeconds));
                SettingHelper.Set_NewQuality(quality);
                _ = ChangeQualityAsync(item, quality, PlaybackRestoreState.ForQualityChange(position, shouldPlay));
            }
            //if (gv_play.ItemsSource == null)
            //{
            //    return;
            //}
            //mediaElement.Stop();
            //SettingHelper.Set_PlayQualit(cb_Quity.SelectedIndex + 1);
            //OpenVideo();
        }
        private void _lastpost_out_Completed(object sender, object e)
        {
            btn_ViewPost.Visibility = Visibility.Collapsed;
        }

        private void btn_ViewPost_Click(object sender, RoutedEventArgs e)
        {
            if (LastPost != 0)
            {
                var session = mediaElement.MediaPlayer.PlaybackSession;
                session.Position = PlaybackPosition.Clamp(TimeSpan.FromSeconds(LastPost), session.NaturalDuration);
                btn_ViewPost.Visibility = Visibility.Collapsed;

            }
        }

        private void btn_VideoInfo_Click(object sender, RoutedEventArgs e)
        {

            sp_View.IsPaneOpen = true;
            grid_Setting.Visibility = Visibility.Visible;
            gv_play.Visibility = Visibility.Collapsed;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Collapsed;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Collapsed;
            //string info = string.Format("视频高度：{0}\r\n视频宽度：{1}\r\n视频长度：{2}\r\n缓冲进度:{3}", mediaElement.NaturalVideoHeight, mediaElement.NaturalVideoWidth, mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Hours.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Minutes.ToString("00") + ":" + mediaElement.MediaPlayer.PlaybackSession.NaturalDuration.TimeSpan.Seconds.ToString("00"), mediaElement.DownloadProgress.ToString("P"));
            //await new MessageDialog(info, "视频信息").ShowAsync();
        }

        private void cb_setting_defu_Checked(object sender, RoutedEventArgs e)
        {
            if (mediaElement == null)
            {
                return;
            }
            mediaElement.Width = this.ActualWidth;
            mediaElement.Height = this.ActualHeight;
            mediaElement.Stretch = Stretch.Uniform;
        }

        private void cb_setting_43_Checked(object sender, RoutedEventArgs e)
        {
            if (mediaElement == null)
            {
                return;
            }
            mediaElement.Stretch = Stretch.Fill;
            mediaElement.Height = this.ActualHeight;
            mediaElement.Width = this.ActualHeight * 4 / 3;
        }

        private void cb_setting_169_Checked(object sender, RoutedEventArgs e)
        {
            if (mediaElement == null)
            {
                return;
            }
            mediaElement.Stretch = Stretch.Fill;
            mediaElement.Height = this.ActualHeight;
            mediaElement.Width = this.ActualHeight * 16 / 9;


        }

        //private void btn_HideInfo_Click(object sender, RoutedEventArgs e)
        //{
        //    //ApplicationView.GetForCurrentView().TryEnterFullScreenMode();
        //    //MaxWIndowsEvent(true);
        //    btn_HideInfo.Visibility = Visibility.Collapsed;
        //    btn_ShowInfo.Visibility = Visibility.Visible;
        //    danmu.SetJJ();
        //}

        //private void btn_ShowInfo_Click(object sender, RoutedEventArgs e)
        //{
        //    //MaxWIndowsEvent(false);
        //    //ApplicationView.GetForCurrentView().ExitFullScreenMode();
        //    btn_HideInfo.Visibility = Visibility.Visible;
        //    btn_ShowInfo.Visibility = Visibility.Collapsed;
        //    danmu.SetJJ();
        //}





        /// <summary>
        /// 设置系统播放控制器
        /// </summary>
        private void SetSystemMediaTransportControl()
        {
            try
            {
                var controls = mediaPlayer.SystemMediaTransportControls;
                SystemMediaTransportControlsDisplayUpdater updater = controls.DisplayUpdater;
                updater.Type = MediaPlaybackType.Video;
                updater.VideoProperties.Subtitle = playNow.VideoTitle;
                updater.VideoProperties.Title = playNow.Title;

                var imageSource = playNow.ImageSrc;
                if (!string.IsNullOrWhiteSpace(imageSource) && imageSource.StartsWith("//"))
                {
                    imageSource = "https:" + imageSource;
                }
                if (!Uri.TryCreate(imageSource, UriKind.Absolute, out Uri thumbnailUri))
                {
                    thumbnailUri = new Uri("ms-appx:///Assets/Logo.png");
                }
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(thumbnailUri);

                updater.Update();
                var timelineProperties = new SystemMediaTransportControlsTimelineProperties();

                timelineProperties.StartTime = TimeSpan.FromSeconds(0);
                timelineProperties.MinSeekTime = TimeSpan.FromSeconds(0);
                timelineProperties.Position = mediaElement.MediaPlayer.PlaybackSession.Position;
                timelineProperties.MaxSeekTime = mediaElement.MediaPlayer.PlaybackSession.NaturalDuration;
                timelineProperties.EndTime = mediaElement.MediaPlayer.PlaybackSession.NaturalDuration;

                controls.UpdateTimelineProperties(timelineProperties);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("设置系统播放控件失败", LogType.ERROR, ex);
            }
        }

        private void menuitem_DM_Click(object sender, RoutedEventArgs e)
        {

            sp_View.IsPaneOpen = true;
            grid_Setting.Visibility = Visibility.Collapsed;
            gv_play.Visibility = Visibility.Collapsed;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Visible;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Collapsed;

        }

        private void UpdateScriptDanmakuInfo(BiliDanmakuLoadResult load)
        {
            // 开关关闭时 mode=8 记在未支持统计中，仍应提示视频包含代码弹幕。
            // 只统计视频加载结果，手动导入和内置示例不计入。
            var disabledCount = 0;
            load?.UnsupportedDanmakuModes?.TryGetValue(8, out disabledCount);
            videoScriptDanmakuCount = (load?.ScriptItems?.Count ?? 0) + disabledCount;
            RefreshScriptDanmakuInfo();
        }

        private void ScriptDanmakuControl_ErrorReported(object sender, ScriptDanmakuErrorEventArgs e)
        {
            if (_isExiting || !ReferenceEquals(sender, scriptDanmakuControl)) return;

            scriptDanmakuDiagnostics.Record(e);
            RefreshScriptDanmakuInfo();
        }

        private void ScriptDanmakuControl_LogReported(object sender, ScriptDanmakuLogEventArgs e)
        {
            if (_isExiting || !ReferenceEquals(sender, scriptDanmakuControl)) return;

            scriptDanmakuDiagnostics.RecordLogs(e);
            // 面板关闭时只记日志，打开「视频信息」时再生成显示文本。
            if (sp_View.IsPaneOpen && grid_Info.Visibility == Visibility.Visible)
                RefreshScriptDanmakuInfo();
        }

        private void RefreshScriptDanmakuInfo()
        {
            panel_ScriptDanmakuInfo.Visibility = videoScriptDanmakuCount > 0 || scriptDanmakuDiagnostics.Count > 0
                || scriptDanmakuDiagnostics.LogCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            txt_ScriptDanmakuCount.Text = videoScriptDanmakuCount.ToString();
            txt_ScriptDanmakuStatus.Text = SettingHelper.Get_EnableScriptDanmaku()
                ? "代码弹幕功能：已开启"
                : "代码弹幕功能：未开启，可在设置中开启「启用M8代码弹幕(Beta)」";
            panel_ScriptDanmakuErrors.Visibility = scriptDanmakuDiagnostics.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            txt_ScriptDanmakuErrorCount.Text = scriptDanmakuDiagnostics.Count.ToString();
            txt_ScriptDanmakuLatestError.Text = scriptDanmakuDiagnostics.LatestError?.Description ?? string.Empty;
            panel_ScriptDanmakuLogs.Visibility = scriptDanmakuDiagnostics.LogCount > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            txt_ScriptDanmakuLogs.Text = scriptDanmakuDiagnostics.LogText;
        }

        private void StartPlaybackNetworkMonitor(ReturnPlayModel result)
        {
            ReleasePlaybackNetworkMonitor();
            playbackNetworkMonitor = new PlaybackNetworkMonitor(result);
            if (playbackNetworkMonitor.SupportsNetworkActivity || playbackNetworkMonitor.IsDash)
            {
                playbackNetworkTimer.Tick += PlaybackNetworkTimer_Tick;
                playbackNetworkTimer.Start();
            }
            RefreshPlaybackNetworkInfo();
            if (sp_View.IsPaneOpen && grid_Info.Visibility == Visibility.Visible)
                _ = EnsurePlaybackBitrateIndexesAsync(playbackNetworkMonitor);
        }

        private async Task EnsurePlaybackBitrateIndexesAsync(PlaybackNetworkMonitor monitor)
        {
            if (monitor == null || !monitor.IsDash) return;
            var load = monitor.EnsureSegmentIndexesAsync();
            RefreshPlaybackNetworkInfo();
            await load;
            if (!_isExiting && ReferenceEquals(playbackNetworkMonitor, monitor)
                && sp_View.IsPaneOpen && grid_Info.Visibility == Visibility.Visible)
                RefreshPlaybackNetworkInfo();
        }

        private void ReleasePlaybackNetworkMonitor()
        {
            playbackNetworkTimer.Stop();
            playbackNetworkTimer.Tick -= PlaybackNetworkTimer_Tick;
            playbackNetworkMonitor?.Dispose();
            playbackNetworkMonitor = null;
            RefreshPlaybackNetworkInfo();
        }

        private void PlaybackNetworkTimer_Tick(object sender, object e)
        {
            var monitor = playbackNetworkMonitor;
            if (monitor != null)
            {
                var position = mediaPlayer?.PlaybackSession.Position.TotalSeconds ?? 0;
                monitor.Statistics.Sample(
                    monitor.GetSegmentBitrate(false, position), monitor.GetSegmentBitrate(true, position));
            }
            // 采样独立于高频弹幕时钟，隐藏面板时不重建 XAML 曲线。
            if (sp_View.IsPaneOpen && grid_Info.Visibility == Visibility.Visible)
                RefreshPlaybackNetworkInfo();
        }

        private void RefreshPlaybackNetworkInfo()
        {
            var monitor = playbackNetworkMonitor;
            var snapshot = monitor?.Statistics.GetSnapshot();
            var position = mediaPlayer?.PlaybackSession.Position.TotalSeconds ?? 0;
            txt_VideoBitrate.Text = FormatSegmentBitrate(monitor, false, position);
            txt_AudioBitrate.Text = monitor == null ? "—"
                : !monitor.HasSeparateAudio ? (monitor.IsDash ? "无音轨" : "不单独提供")
                : FormatSegmentBitrate(monitor, true, position);
            txt_VideoHost.Text = snapshot?.VideoHost ?? "—";
            txt_AudioHost.Text = monitor == null ? "—"
                : monitor.HasSeparateAudio ? snapshot.AudioHost ?? "未知"
                : monitor.IsDash ? "无音轨" : "不单独提供";
            txt_NetworkActivity.Text = monitor == null ? "—"
                : monitor.SupportsNetworkActivity ? FormatNetworkActivity(snapshot.NetworkActivitySamples) : "暂不支持";
            line_VideoBitrate.Points = CreateSegmentBitratePoints(snapshot?.VideoBitrateSamples);
            line_AudioBitrate.Points = CreateSegmentBitratePoints(snapshot?.AudioBitrateSamples);
            line_NetworkActivity.Points = CreateNetworkSamplePoints(snapshot?.NetworkActivitySamples);
        }

        private static string FormatSegmentBitrate(PlaybackNetworkMonitor monitor, bool isAudio, double position)
        {
            if (monitor == null) return "—";
            if (!monitor.IsDash) return "暂不支持";
            var bitrate = monitor.GetSegmentBitrate(isAudio, position);
            if (bitrate.HasValue)
                return (bitrate.Value / 1000).ToString("0.##", CultureInfo.CurrentCulture) + " Kbps";
            return monitor.IsLoadingSegmentIndexes ? "读取中" : "分段数据不可用";
        }

        private static PointCollection CreateSegmentBitratePoints(double?[] samples)
        {
            if (samples == null) return new PointCollection();
            // 未知分段留作缺口，不把缺失数据当成 0 Kbps，也不跨缺口连线。
            int lastMissing = Array.FindLastIndex(samples, value => !value.HasValue);
            return CreateNetworkSamplePoints(samples.Skip(lastMissing + 1).Select(value => value.Value).ToArray());
        }

        private static string FormatNetworkActivity(double[] samples)
        {
            var activity = samples.Length == 0 ? 0 : samples[samples.Length - 1];
            return activity.ToString("0", CultureInfo.CurrentCulture) + " KB";
        }

        private static PointCollection CreateNetworkSamplePoints(double[] samples)
        {
            var points = new PointCollection();
            if (samples == null || samples.Length == 0) return points;
            var maximum = Math.Max(1, samples.Max());
            int padding = PlaybackNetworkStatistics.HistoryLength - samples.Length;
            for (int i = 0; i < PlaybackNetworkStatistics.HistoryLength; i++)
            {
                var speed = i < padding ? 0 : samples[i - padding];
                points.Add(new Point(i * 120.0 / (PlaybackNetworkStatistics.HistoryLength - 1), 21 - speed / maximum * 20));
            }
            return points;
        }

        private void menuitem_Info_Click(object sender, RoutedEventArgs e)
        {
            RefreshPlaybackNetworkInfo();
            RefreshScriptDanmakuInfo();
            sp_View.IsPaneOpen = true;
            if (playNow != null && DanMuPool != null)
            {
                txt_Num.Text = DanMuPool.Count.ToString();
                txt_sId.Text = playNow.Aid;
                txt_eId.Text = playNow.Mid;
            }
            grid_Setting.Visibility = Visibility.Collapsed;
            gv_play.Visibility = Visibility.Collapsed;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Collapsed;
            grid_Info.Visibility = Visibility.Visible;
            _ = EnsurePlaybackBitrateIndexesAsync(playbackNetworkMonitor);
        }

        #region 设置
        private void sw_DanmuBorder_Toggled(object sender, RoutedEventArgs e)
        {
            //danmu.D_Border = sw_DanmuBorder.IsOn;
            SettingHelper.Set_DMBorder(sw_DanmuBorder.IsOn);
        }

        private void slider_DanmuSize_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            danmu.DanmakuSizeZoom = slider_DanmuSize.Value;

            SettingHelper.Set_NewDMSize(slider_DanmuSize.Value);
        }

        private void cb_Font_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            //switch (cb_Font.SelectedIndex)
            //{
            //    case 0:
            //        danmu.fontFamily = "默认";
            //        break;
            //    case 1:
            //        danmu.fontFamily = "微软雅黑";
            //        break;
            //    case 2:
            //        danmu.fontFamily = "黑体";
            //        break;
            //    case 3:
            //        danmu.fontFamily = "楷体";
            //        break;
            //    case 4:
            //        danmu.fontFamily = "宋体";
            //        break;
            //    case 5:
            //        danmu.fontFamily = "等线";
            //        break;
            //    default:
            //        break;
            //}
            if (cb_Font.SelectedItem == null)
            {
                return;
            }
            SettingHelper.Set_DanmuFont(cb_Font.SelectedItem.ToString());
            danmu.DanmakuFontFamily = cb_Font.SelectedItem.ToString();
        }

        private void slider_DanmuSpeed_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            danmu.DanmakuDuration = Convert.ToInt32(slider_DanmuSpeed.Value);
            if (slider_DanmuSpeed.Value == 0 || slider_DanmuSpeed.Value == -1)
            {
                return;
            }
            SettingHelper.Set_DMSpeed(slider_DanmuSpeed.Value);
        }

        private void slider_DanmuTran_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            if (slider_DanmuTran.Value == 0 || slider_DanmuTran.Value == -1)
            {
                return;
            }
            danmu.Opacity = slider_DanmuTran.Value;
            SettingHelper.Set_NewDMTran(slider_DanmuTran.Value);
        }
        private void slider_Num_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            DanmuNum = Convert.ToInt32(slider_Num.Value);
            SettingHelper.Set_DMNumber(Convert.ToInt32(slider_Num.Value));
        }




        /// <summary>
        /// 按当前掩码同步弹幕层可见性与入口摘要。
        /// 滚动与逆向滚动共用 grid_Scroll，按两者的并集决定这一层的显示。
        /// </summary>
        private void ApplyDanmakuLocationVisibility()
        {
            var mask = SettingHelper.Get_DanmakuLocationTypes();
            var changed = mask != danmakuLocationMask;
            danmakuLocationMask = mask;
            if (changed)
            {
                ++danmakuDisplayVersion;
                SyncScriptDanmakuComments();
            }
            if (danmu != null)
            {
                SetDanmakuGridVisibility(
                    NSDanmaku.Model.DanmakuLocation.Scroll,
                    SettingHelper.Is_DanmakuLocationTypeEnabled(
                        mask,
                        NSDanmaku.Model.DanmakuLocation.Scroll)
                    || SettingHelper.Is_DanmakuLocationTypeEnabled(
                        mask,
                        NSDanmaku.Model.DanmakuLocation.ReverseScroll));
                SetDanmakuGridVisibility(
                    NSDanmaku.Model.DanmakuLocation.Top,
                    SettingHelper.Is_DanmakuLocationTypeEnabled(
                        mask,
                        NSDanmaku.Model.DanmakuLocation.Top));
                SetDanmakuGridVisibility(
                    NSDanmaku.Model.DanmakuLocation.Bottom,
                    SettingHelper.Is_DanmakuLocationTypeEnabled(
                        mask,
                        NSDanmaku.Model.DanmakuLocation.Bottom));
            }

            btn_DanmakuLocationTypes.Content = DanmakuLocationTypeDialog.GetShortSummary();
            ApplyBasDanmakuVisibility();
            SyncPositionDanmakuPlayback();
        }

        /// <summary>
        /// 按设置同步 BAS 弹幕。开关关闭时销毁控件并结束它的 WebView2——Close() 是终态，
        /// 重新打开只能重建实例，所以这里不保留控件。BasDanmuPool 保留，重开不必重新请求数据。
        /// </summary>
        private void ApplyBasDanmakuVisibility()
        {
            if (!SettingHelper.Get_BasDanmakuEnabled())
            {
                ReleaseBasDanmakuControl();
                ResetBasDanmakuWindow();
                ResetBasDanmakuPositionTracking();
                return;
            }

            if (!EnsureBasDanmakuControl())
            {
                return;
            }

            if (LoadDanmu)
            {
                _ = basDanmakuControl.SetVisibleAsync(true);
            }

            var session = mediaPlayer?.PlaybackSession;
            if (session != null)
            {
                EnsureBasDanmakuWindow(
                    Math.Max(0, session.Position.TotalSeconds),
                    session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu,
                    true);
            }
        }

        private bool IsDanmakuLocationEnabled(NSDanmaku.Model.DanmakuLocation location)
        {
            if (danmakuLocationMask < 0)
            {
                danmakuLocationMask = SettingHelper.Get_DanmakuLocationTypes();
            }

            return SettingHelper.Is_DanmakuLocationTypeEnabled(danmakuLocationMask, location);
        }

        private void SetDanmakuGridVisibility(
            NSDanmaku.Model.DanmakuLocation location,
            bool visible)
        {
            if (visible)
            {
                danmu.ShowDanmaku(location);
            }
            else
            {
                danmu.HideDanmaku(location);
            }
        }

        private async void DanmakuLocationTypes_Click(object sender, RoutedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }

            if (!await DanmakuLocationTypeDialog.ShowAsync())
            {
                return;
            }

            // 选择可能来自设置页的对话框，这里按最新掩码重新同步入口摘要
            ApplyDanmakuLocationVisibility();
        }


        #endregion

        protected override Size MeasureOverride(Size availableSize)
        {

            return base.MeasureOverride(availableSize);
        }





        private async void menuitem_UpdateDanmu_Click(object sender, RoutedEventArgs e)
        {
            var item = playNow;
            if (item == null)
            {
                return;
            }

            var requestId = playbackRequestGate.Current;
            var cancellationToken = BeginDanmakuLoading();
            try
            {
                var danmakuResult = await LoadCompleteDanmakuOrEmptyAsync(
                    Convert.ToInt64(item.Aid),
                    Convert.ToInt64(item.Mid),
                    item.Duration,
                    cancellationToken);
                if (cancellationToken.IsCancellationRequested
                    || !IsPlaybackRequestCurrent(requestId, item))
                {
                    return;
                }

                SetDanmakuPool(danmakuResult.Items);
                SetBasDanmakuPool(danmakuResult.BasItems);
                SetVideoScriptDanmakuPool(danmakuResult.ScriptItems);
                UpdateScriptDanmakuInfo(danmakuResult);
                await LoadInteractiveDanmakuAsync(item, requestId);
                if (!cancellationToken.IsCancellationRequested
                    && IsPlaybackRequestCurrent(requestId, item))
                {
                    Utils.ShowMessageToast("已经更新弹幕池", 3000);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("更新弹幕池失败", LogType.ERROR, ex);
            }

        }


        private void sw_MergeDanmu_Toggled(object sender, RoutedEventArgs e)
        {
            SettingHelper.Set_MergeDanmu(sw_MergeDanmu.IsOn);
            mergeDanmu = sw_MergeDanmu.IsOn;
        }

        private void UpdateInteractiveDanmakuTypeSummary()
        {
            // 面板宽度有限，用短摘要避免与左侧标签重叠
            btn_InteractiveDanmakuTypes.Content = InteractiveDanmakuTypeDialog.GetShortSummary();
        }

        private async void InteractiveDanmakuTypes_Click(object sender, RoutedEventArgs e)
        {
            if (!await InteractiveDanmakuTypeDialog.ShowAsync())
            {
                return;
            }

            UpdateInteractiveDanmakuTypeSummary();
            if (!SettingHelper.Get_AnyInteractiveDanmakuTypeEnabled())
            {
                ClearInteractiveDanmaku();
                return;
            }

            // 弹幕池一次加载包含全部类型，只在尚未加载时重新拉取，其余情况只需按类型重算当前显示
            if (playNow != null
                && (interactiveDanmakuPool == null || interactiveDanmakuPool.Count == 0))
            {
                await LoadInteractiveDanmakuAsync(playNow);
            }
            HandleInteractiveDanmakuPosition();
        }

        private void ApplyDanmakuRenderCompatibilityMode()
        {
            bool enabled = SettingHelper.Get_DanmakuRenderCompatibilityMode();
            if (danmu != null) danmu.DanmakuRenderCompatibilityMode = enabled;
            sw_DanmakuRenderCompatibilityMode.IsOn = enabled;
        }

        private void sw_DanmakuRenderCompatibilityMode_Toggled(object sender, RoutedEventArgs e)
        {
            if (settingFlag) return;
            bool enabled = sw_DanmakuRenderCompatibilityMode.IsOn;
            if (SettingHelper.Get_DanmakuRenderCompatibilityMode() != enabled)
                SettingHelper.Set_DanmakuRenderCompatibilityMode(enabled);
            if (danmu != null) danmu.DanmakuRenderCompatibilityMode = enabled;
        }

        private void sw_UseNewDanmakuInterface_Toggled(object sender, RoutedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }

            SettingHelper.Set_UseNewDanmakuInterface(sw_UseNewDanmakuInterface.IsOn);
        }

        private void MTC_OpenDanmaku(object sender, bool e)
        {
            LoadDanmu = e;
            if (e)
            {
                //弹幕开关重新打开时 BAS 控件可能已被释放（开关关闭时销毁），这里按需重建
                ApplyBasDanmakuVisibility();
            }
            else if (basDanmakuControl != null)
            {
                _ = basDanmakuControl.SetVisibleAsync(false);
            }

            SyncBasDanmakuPlaybackState();
            _ = scriptDanmakuControl?.SetVisibleAsync(e);
            SyncScriptDanmakuPlaybackState();
            SyncPositionDanmakuPlayback();
            if (!e)
            {
                currentInteractiveDanmaku = null;
                interactiveDanmakuControl.HideItem();
            }
        }

        private async void ScriptDanmakuControl_ActionRequested(
            object sender,
            ScriptDanmakuActionEventArgs e)
        {
            if (_isExiting || isPlaybackLocked || e == null || !ReferenceEquals(sender, scriptDanmakuControl))
            {
                return;
            }

            switch (e.Action)
            {
                case ScriptDanmakuActionKind.Pause:
                    mediaPlayer?.Pause();
                    break;
                case ScriptDanmakuActionKind.Play:
                    mediaPlayer?.Play();
                    break;
                case ScriptDanmakuActionKind.Seek:
                    SeekFromScriptDanmaku(e.PositionSeconds);
                    break;
                case ScriptDanmakuActionKind.Navigate:
                    await NavigateFromScriptDanmakuAsync(e.Url);
                    break;
            }
        }

        private void ScriptDanmakuControl_OrdinaryDanmakuSuppressionChanged(object sender, bool suppressed)
        {
            if (!ReferenceEquals(sender, scriptDanmakuControl)) return;
            ordinaryDanmakuSuppressed = suppressed;
            if (suppressed) danmu?.ClearAll();
            ApplyOrdinaryDanmakuSuppression();
        }

        private void ApplyOrdinaryDanmakuSuppression()
        {
            // 独立于总开关和各位置类型的 Visibility，恢复时保留用户原来的设置。
            if (danmu != null) danmu.Opacity = ordinaryDanmakuSuppressed ? 0 : 1;
            SyncPositionDanmakuPlayback();
        }

        private void SeekFromScriptDanmaku(double positionSeconds)
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null)
            {
                return;
            }

            var duration = session.NaturalDuration.TotalSeconds;
            var target = Math.Max(0, positionSeconds);
            if (duration > 0 && target > duration)
            {
                target = duration;
            }

            scriptDanmakuSeekState.Begin(session.Position.TotalSeconds, target);
            lastScriptDanmakuPosition = target;
            lastScriptDanmakuPositionAt = DateTime.UtcNow;
            // 投递请求目标，不能把异步 Position setter 后立即读出的旧进度当成确认。
            _ = scriptDanmakuControl?.SeekAsync(target,
                session.PlaybackState == MediaPlaybackState.Playing && LoadDanmu,
                GetScriptDanmakuPlaybackRate(), fromScript: true);
            session.Position = TimeSpan.FromSeconds(target);
            SyncPositionDanmakuPlayback();
        }

        private async Task NavigateFromScriptDanmakuAsync(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(uri.Host, "www.bilibili.com", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(uri.Host, "bilibili.com", StringComparison.OrdinalIgnoreCase)))
            {
                LogHelper.WriteLog("忽略不受支持的代码弹幕跳转：" + (url ?? string.Empty), LogType.ERROR);
                return;
            }

            try
            {
                mediaPlayer?.Pause();
                if (!await MessageCenter.HandleUrl(url))
                {
                    MessageCenter.SendNavigateTo(NavigateMode.Info, typeof(WebPage), url);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("处理代码弹幕跳转失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("代码弹幕跳转失败");
            }
        }

        private async void BasDanmakuControl_ActionRequested(
            object sender,
            BasDanmakuActionEventArgs e)
        {
            if (_isExiting || isPlaybackLocked || e == null)
            {
                return;
            }

            switch (e.Action)
            {
                case BasDanmakuActionKind.Pause:
                    mediaPlayer?.Pause();
                    break;
                case BasDanmakuActionKind.Seek:
                    SeekFromBasDanmaku(e.PositionSeconds);
                    break;
                case BasDanmakuActionKind.Navigate:
                    //跳转要关掉 BAS 弹幕的 WebView2，而这一路是从 WebView2 自己的
                    //WebMessageReceived 事件里同步回调进来的，直接在里面销毁宿主会出问题；
                    //先让出一条消息循环再处理
                    await Task.Yield();
                    if (_isExiting || isPlaybackLocked) return;
                    await NavigateFromBasDanmakuAsync(e.Url);
                    break;
            }
        }

        private void SeekFromBasDanmaku(double positionSeconds)
        {
            var session = mediaPlayer?.PlaybackSession;
            if (session == null
                || double.IsNaN(positionSeconds)
                || double.IsInfinity(positionSeconds)
                || positionSeconds < 0)
            {
                return;
            }

            session.Position = PlaybackPosition.Clamp(
                TimeSpan.FromSeconds(positionSeconds),
                session.NaturalDuration);
            SyncBasDanmakuPosition();
        }

        private async Task NavigateFromBasDanmakuAsync(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(uri.Host, "www.bilibili.com", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(uri.Host, "bilibili.com", StringComparison.OrdinalIgnoreCase)))
            {
                LogHelper.WriteLog("忽略不受支持的 BAS 弹幕跳转：" + (url ?? string.Empty), LogType.ERROR);
                return;
            }

            try
            {
                //跳转目标是 Info 帧还是 Play 帧由 MessageCenter 解析决定，事先不知道，
                //但无论哪种都必须先退出播放页：play_frame 的 z-order 在 frame 之上，
                //不退掉就会盖住 Info 帧的目标页面，看起来像「没有跳转」
                await ExitPlayerForNavigationAsync();
                if (!await MessageCenter.HandleUrl(url))
                {
                    MessageCenter.SendNavigateTo(NavigateMode.Info, typeof(WebPage), url);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("处理 BAS 弹幕跳转失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("BAS 弹幕跳转失败");
            }
        }

        /// <summary>
        /// 跳转到别的页面之前退出播放页：停播、释放播放器、收起 play_frame。
        /// </summary>
        private async Task ExitPlayerForNavigationAsync()
        {
            BeginExit();
            await ClosePlayerAsync();
            if (Frame?.CanGoBack == true)
            {
                Frame.GoBack();
            }
            else
            {
                Frame.Visibility = Visibility.Collapsed;
            }
        }

        private async void InteractiveDanmakuControl_ActionRequested(
            object sender,
            InteractiveDanmakuActionEventArgs e)
        {
            if (_isExiting || isPlaybackLocked) return;
            var item = e?.Item;
            var playbackItem = playNow;
            if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
            {
                return;
            }

            switch (e.Action)
            {
                case InteractiveDanmakuActionKind.OpenUser:
                {
                    if (item.SenderMid <= 0)
                    {
                        interactiveDanmakuControl.ShowStatus("该互动弹幕没有可打开的 UP 主");
                        return;
                    }

                    MessageCenter.SendNavigateTo(
                        NavigateMode.Info,
                        typeof(UserCenterPage),
                        item.SenderMid.ToString());
                    return;
                }
                case InteractiveDanmakuActionKind.OpenVideo:
                {
                    var targetVideo = item.Type == InteractiveDanmakuType.Link
                        ? (!string.IsNullOrWhiteSpace(item.RelatedBvid)
                            ? item.RelatedBvid
                            : item.RelatedAid > 0 ? item.RelatedAid.ToString() : string.Empty)
                        : item.Type == InteractiveDanmakuType.Attention
                            && item.AttentionType != 0
                            && playbackItem != null
                            ? playbackItem.Aid
                            : string.Empty;
                    if (string.IsNullOrWhiteSpace(targetVideo))
                    {
                        interactiveDanmakuControl.ShowStatus("该互动弹幕没有关联视频");
                        return;
                    }

                    await ExitPlayerForNavigationAsync();

                    MessageCenter.SendNavigateTo(
                        NavigateMode.Info,
                        typeof(VideoViewPage),
                        targetVideo);
                    return;
                }
                case InteractiveDanmakuActionKind.Follow:
                {
                    if (item.Type != InteractiveDanmakuType.Attention || item.SenderMid <= 0)
                    {
                        interactiveDanmakuControl.ShowStatus("该互动弹幕没有可关注的 UP 主");
                        return;
                    }

                    if (!ApiHelper.IsLogin())
                    {
                        var loggedIn = await Utils.ShowLoginDialog();
                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        if (!loggedIn)
                        {
                            interactiveDanmakuControl.ShowStatus("请先登录");
                            return;
                        }
                    }

                    if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                    {
                        return;
                    }

                    interactiveDanmakuControl.SetActionEnabled(false);
                    try
                    {
                        var followResult = await new Account().Follow(item.SenderMid.ToString());
                        if (followResult != null && followResult.success)
                        {
                            item.AttentionSubmitted = true;
                        }

                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        if (followResult == null || !followResult.success)
                        {
                            interactiveDanmakuControl.ShowStatus(
                                string.IsNullOrWhiteSpace(followResult?.message)
                                    ? "关注失败"
                                    : followResult.message);
                            interactiveDanmakuControl.SetActionEnabled(true);
                            return;
                        }

                        interactiveDanmakuControl.ShowStatus("关注成功");
                        interactiveDanmakuControl.ShowAttentionResult();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLog("关注互动弹幕 UP 主失败", LogType.ERROR, ex);
                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        interactiveDanmakuControl.ShowStatus("关注失败");
                        interactiveDanmakuControl.SetActionEnabled(true);
                    }
                    return;
                }
                case InteractiveDanmakuActionKind.Triple:
                {
                    if (item.Type != InteractiveDanmakuType.Attention || item.AttentionType == 0)
                    {
                        interactiveDanmakuControl.ShowStatus("该互动弹幕不支持一键三连");
                        return;
                    }

                    var videoAid = playbackItem?.Aid;
                    if (string.IsNullOrWhiteSpace(videoAid))
                    {
                        interactiveDanmakuControl.ShowStatus("当前视频不支持一键三连");
                        return;
                    }

                    if (!ApiHelper.IsLogin())
                    {
                        var loggedIn = await Utils.ShowLoginDialog();
                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        if (!loggedIn)
                        {
                            interactiveDanmakuControl.ShowStatus("请先登录");
                            return;
                        }
                    }

                    if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                    {
                        return;
                    }

                    interactiveDanmakuControl.SetActionEnabled(false);
                    try
                    {
                        var tripleResult = await new VideoAPI().Triple(videoAid).Request();
                        var tripleData = tripleResult != null && tripleResult.status
                            ? await tripleResult.GetJson<ApiDataModel<JObject>>()
                            : null;
                        var isSuccess = tripleData != null && tripleData.success;
                        if (isSuccess)
                        {
                            item.TripleSubmitted = true;
                        }

                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        if (!isSuccess)
                        {
                            var message = !string.IsNullOrWhiteSpace(tripleData?.message)
                                ? tripleData.message
                                : !string.IsNullOrWhiteSpace(tripleResult?.message)
                                    ? tripleResult.message
                                    : "三连失败";
                            interactiveDanmakuControl.ShowStatus(message);
                            interactiveDanmakuControl.SetActionEnabled(true);
                            return;
                        }

                        interactiveDanmakuControl.ShowStatus("三连完成");
                        interactiveDanmakuControl.ShowTripleResult();
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLog("互动弹幕一键三连失败", LogType.ERROR, ex);
                        if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                        {
                            return;
                        }

                        interactiveDanmakuControl.ShowStatus("三连失败");
                        interactiveDanmakuControl.SetActionEnabled(true);
                    }
                    return;
                }
                case InteractiveDanmakuActionKind.Submit:
                {
                    break;
                }
                default:
                {
                    return;
                }
            }

            if (item.Type != InteractiveDanmakuType.Vote
                    && item.Type != InteractiveDanmakuType.Grade)
            {
                interactiveDanmakuControl.ShowStatus("当前互动弹幕不支持提交");
                return;
            }

            if (!ApiHelper.IsLogin())
            {
                var loggedIn = await Utils.ShowLoginDialog();
                if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                {
                    return;
                }

                if (!loggedIn)
                {
                    interactiveDanmakuControl.ShowStatus("请先登录");
                    return;
                }
            }

            if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
            {
                return;
            }

            if (!long.TryParse(playbackItem.Aid, out var aid)
                || !long.TryParse(playbackItem.Mid, out var cid))
            {
                interactiveDanmakuControl.ShowStatus("当前视频不支持提交");
                return;
            }

            var position = mediaPlayer?.PlaybackSession.Position.TotalMilliseconds ?? item.Progress;
            var progress = position > int.MaxValue
                ? int.MaxValue
                : Math.Max(0, Convert.ToInt32(position));
            var selectedValue = e.Value;
            interactiveDanmakuControl.SetActionEnabled(false);

            try
            {
                InteractiveDanmakuSubmitResult result;
                if (item.Type == InteractiveDanmakuType.Vote)
                {
                    result = await InteractiveDanmakuService.SubmitVoteAsync(
                        aid,
                        cid,
                        progress,
                        item.VoteId,
                        selectedValue);
                }
                else
                {
                    result = await InteractiveDanmakuService.SubmitGradeAsync(
                        aid,
                        cid,
                        progress,
                        item.GradeId,
                        selectedValue * 2);
                }

                if (result != null && result.Success)
                {
                    MarkInteractiveDanmakuSubmitted(item, selectedValue);
                }

                if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                {
                    return;
                }

                interactiveDanmakuControl.ShowStatus(result?.Message);
                if (result == null || !result.Success)
                {
                    interactiveDanmakuControl.SetActionEnabled(true);
                }
                else if (item.Type == InteractiveDanmakuType.Vote)
                {
                    interactiveDanmakuControl.ShowVoteResult(selectedValue);
                }
                else
                {
                    interactiveDanmakuControl.ShowGradeResult(selectedValue);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("提交互动弹幕失败", LogType.ERROR, ex);
                if (!IsCurrentInteractiveDanmakuItem(item, playbackItem))
                {
                    return;
                }

                interactiveDanmakuControl.ShowStatus("提交互动弹幕失败");
                interactiveDanmakuControl.SetActionEnabled(true);
            }
        }

        private bool IsCurrentInteractiveDanmakuItem(
            InteractiveDanmakuModel item,
            PlayerModel playbackItem)
        {
            return item != null
                && ReferenceEquals(playNow, playbackItem)
                && interactiveDanmakuControl != null
                && interactiveDanmakuControl.IsShowingItem(item);
        }

        private static void MarkInteractiveDanmakuSubmitted(
            InteractiveDanmakuModel item,
            int selectedValue)
        {
            if (item == null)
            {
                return;
            }

            if (item.Type == InteractiveDanmakuType.Vote)
            {
                if (item.VoteSubmitted)
                {
                    return;
                }

                var selectedOption = item.Options.FirstOrDefault(
                    option => option.Index == selectedValue);
                if (selectedOption != null)
                {
                    selectedOption.Count = Math.Max(0, selectedOption.Count) + 1;
                }

                item.SelectedVoteOption = selectedValue;
                item.VoteSubmitted = true;
                return;
            }

            if (item.Type != InteractiveDanmakuType.Grade || item.GradeSubmitted)
            {
                return;
            }

            var selectedScore = Math.Max(1, Math.Min(5, selectedValue));
            var previousCount = Math.Max(0, item.Count);
            var previousAverageScore = Math.Max(0, item.AverageScore);
            var submittedScore = selectedScore * 2;
            item.Count = previousCount + 1;
            item.AverageScore = previousCount <= 0
                ? submittedScore
                : (previousAverageScore * previousCount + submittedScore) / item.Count;
            item.SelectedGradeScore = selectedScore;
            item.GradeSubmitted = true;
        }

        private void MTC_ExitPlayer(object sender, EventArgs e)
        {
            this.Frame.GoBack();
        }

        private async void MTC_OnMiniWindows(object sender, EventArgs e)
        {
            if (ApplicationView.GetForCurrentView().IsViewModeSupported(ApplicationViewMode.CompactOverlay))
            {
                await ApplicationView.GetForCurrentView().TryEnterViewModeAsync(ApplicationViewMode.CompactOverlay);
                danmu.ClearAll();
                danmu.DanmakuDuration = 5;
                danmu.DanmakuSizeZoom = 0.5;
            }
        }

        private async void MTC_OnExitMiniWindows(object sender, EventArgs e)
        {
            await ApplicationView.GetForCurrentView().TryEnterViewModeAsync(ApplicationViewMode.Default);
            danmu.ClearAll();
            danmu.DanmakuDuration = SettingHelper.Get_DMSpeed().ToInt32();
            danmu.DanmakuSizeZoom = SettingHelper.Get_NewDMSize();
        }

        private void MTC_DanmakuSetting(object sender, EventArgs e)
        {
            sp_View.IsPaneOpen = true;
            grid_Setting.Visibility = Visibility.Collapsed;
            gv_play.Visibility = Visibility.Collapsed;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Visible;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Collapsed;
        }

        private void MTC_SelectList(object sender, EventArgs e)
        {
            if (playNow.isInteraction)
            {
                gv_story_list.Visibility = Visibility.Visible;
                gv_play.Visibility = Visibility.Collapsed;

            }
            else
            {
                gv_play.Visibility = Visibility.Visible;
                gv_story_list.Visibility = Visibility.Collapsed;
            }

            grid_Setting.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Collapsed;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Collapsed;

            sp_View.IsPaneOpen = true;
        }

        private async void MTC_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (isPlaybackLocked)
            {
                e.Handled = true;
                return;
            }
            if (IsTapFromPlayerOverlay(e.OriginalSource as DependencyObject)) return;
            var request = playbackRequestGate.Current;
            var scriptControl = scriptDanmakuControl;
            if (LoadDanmu && scriptControl != null && scriptControl.ActualWidth > 0 && scriptControl.ActualHeight > 0)
            {
                var point = e.GetPosition(scriptControl);
                if (await scriptControl.TryHandleTapAsync(point.X / scriptControl.ActualWidth, point.Y / scriptControl.ActualHeight, false))
                {
                    e.Handled = true;
                    return;
                }
            }
            if (_isExiting || isPlaybackLocked || !playbackRequestGate.IsCurrent(request)
                || !ReferenceEquals(scriptControl, scriptDanmakuControl)) return;
            if (e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Touch)
            {
                if (mediaElement.MediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                {
                    mediaElement.MediaPlayer.Pause();
                }
                else
                {
                    mediaElement.MediaPlayer.Play();
                }
            }
            else if (e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Mouse)
            {
                if (MTC.IsFullWindow)
                {
                    MTC.ExitFull();
                    //mediaElement.IsFullWindow = false;
                }
                else
                {
                    MTC.ToFull();
                    //mediaElement.IsFullWindow = true;
                }
            }
        }

        private void MTC_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (SettingHelper.IsPc() && e.PointerDeviceType == Windows.Devices.Input.PointerDeviceType.Mouse)
            {
                if (mediaElement.MediaPlayer.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
                {
                    mediaElement.MediaPlayer.Pause();
                }
                else
                {
                    mediaElement.MediaPlayer.Play();
                }
            }
        }

        private void MTC_Next(object sender, EventArgs e)
        {
            gv_play.SelectedIndex += 1;
        }

        private void MTC_Previous(object sender, EventArgs e)
        {
            gv_play.SelectedIndex -= 1;
        }

        private async void MTC_SendDanmakued(object sender, EventArgs e)
        {
            if (!ApiHelper.IsLogin() && !await Utils.ShowLoginDialog())
            {
                Utils.ShowMessageToast("请先登录!", 3000);
            }
            CoreWindow.GetForCurrentThread().KeyDown -= PlayerPage_KeyDown;
            CoreWindow.GetForCurrentThread().KeyUp -= PlayerPage_KeyUp;
            hidePointerFlag = true;
            mediaElement.MediaPlayer.Pause();
            SendDanmakuDialog dialog = new SendDanmakuDialog(playNow.Aid, playNow.Mid, mediaElement.MediaPlayer.PlaybackSession.Position.TotalSeconds);
            dialog.DanmakuSended += new EventHandler<SendDanmakuModel>(async (obj, item) =>
            {
                var scriptControl = scriptDanmakuControl;
                var displayVersion = danmakuDisplayVersion;
                var comment = new ScriptDanmakuComment
                {
                    txt = item.text ?? string.Empty,
                    time = mediaElement.MediaPlayer.PlaybackSession.Position.TotalSeconds,
                    color = ToScriptDanmakuColor(item.color),
                    pool = 0,
                    // SendDanmakuModel.location 本身就用 B 站的 mode 编号（1/4/5），
                    // 与 M8 的 CommentData.mode 同一套，直接透传。
                    mode = item.location,
                    fontSize = 25
                };
                if (scriptControl != null) await scriptControl.PushSentCommentAsync(comment);
                var visible = scriptControl == null || await scriptControl.FilterOrdinaryDanmakuAsync(comment);
                if (_isExiting || displayVersion != danmakuDisplayVersion
                    || !ReferenceEquals(scriptControl, scriptDanmakuControl)) return;

                if (visible && !ordinaryDanmakuSuppressed && item.location == 1)
                {
                    _ = danmu.AddScrollDanmu(new NSDanmaku.Model.DanmakuModel { text = item.text, color = item.color.ToColor(), size = 25 }, true);
                }
                if (visible && !ordinaryDanmakuSuppressed && item.location == 4)
                {
                    _ = danmu.AddBottomDanmu(new NSDanmaku.Model.DanmakuModel { text = item.text, color = item.color.ToColor(), size = 25 }, true);
                }
                if (visible && !ordinaryDanmakuSuppressed && item.location == 5)
                {
                    _ = danmu.AddTopDanmu(new NSDanmaku.Model.DanmakuModel { text = item.text, color = item.color.ToColor(), size = 25 }, true);
                }
                mediaElement.MediaPlayer.Play();
            });
            await dialog.ShowAsync();
            CoreWindow.GetForCurrentThread().KeyDown += PlayerPage_KeyDown;
            CoreWindow.GetForCurrentThread().KeyUp += PlayerPage_KeyUp;
            hidePointerFlag = false;
            mediaElement.MediaPlayer.Play();
        }

        private void MTC_ShareEvent(object sender, EventArgs e)
        {
            Utils.SetClipboard(string.Format("https://www.bilibili.com/video/av{0}", playNow.Aid));
            Utils.ShowMessageToast("已将内容复制到剪切板", 3000);
        }

        private async void MTC_CoinsEvent(object sender, EventArgs e)
        {
            if (SettingHelper.IsPc())
            {
                MessageDialog messageDialog = new MessageDialog("确定要投币吗?", "投币");
                messageDialog.Commands.Add(new UICommand("投币X1", (com) => { TouBi(1); }, "1"));
                messageDialog.Commands.Add(new UICommand("投币X2", (com) => { TouBi(2); }, "2"));
                messageDialog.Commands.Add(new UICommand("取消", (com) => { }, "0"));
                await messageDialog.ShowAsync();
            }
            else
            {
                MenuFlyout menuFlyout = new MenuFlyout();
                var menu1 = new MenuFlyoutItem() { Text = "投币X1" };
                menu1.Click += new RoutedEventHandler((x, y) => { TouBi(1); });
                var menu2 = new MenuFlyoutItem() { Text = "投币X2" };
                menu2.Click += new RoutedEventHandler((x, y) => { TouBi(2); });
                menuFlyout.Items.Add(menu1);
                menuFlyout.Items.Add(menu2);

                menuFlyout.ShowAt(sender as AppBarButton);
            }

        }
        public async void TouBi(int num)
        {
            if (!ApiHelper.IsLogin() && !await Utils.ShowLoginDialog())
            {
                Utils.ShowMessageToast("请先登录!", 3000);
            }

            try
            {
                WebClientClass wc = new WebClientClass();
                Uri ReUri = new Uri("https://app.bilibili.com/x/v2/view/coin/add");
                string QuStr = string.Format("access_key={0}&aid={1}&appkey={2}&build=540000&from=7&mid={3}&platform=android&&multiply={4}&ts={5}", ApiHelper.access_key, playNow.Aid, ApiHelper.AndroidKey.Appkey, ApiHelper.GetUserId(), num, ApiHelper.GetTimeSpan);
                QuStr += "&sign=" + ApiHelper.GetSign(QuStr);
                string result = await WebClientClass.PostResults(ReUri, QuStr);
                JObject jObject = JObject.Parse(result);
                if (Convert.ToInt32(jObject["code"].ToString()) == 0)
                {
                    Utils.ShowMessageToast("投币成功！", 3000);
                }
                else
                {
                    Utils.ShowMessageToast(jObject["message"].ToString(), 3000);
                }
            }
            catch (Exception ex)
            {
                Utils.ShowMessageToast("投币时发生错误\r\n" + ex.Message, 3000);
            }

        }

        private void cb_Style_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cb_Style.SelectedIndex == -1 || danmu == null)
            {
                return;
            }
            danmu.DanmakuStyle = (NSDanmaku.Model.DanmakuBorderStyle)cb_Style.SelectedIndex;
            SettingHelper.Set_DMStyle(cb_Style.SelectedIndex);

        }

        private void sw_DanmuNotSubtitle_Toggled(object sender, RoutedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            danmu.DanmakuArea = sw_DanmuNotSubtitle.IsOn ? 0.5 : 1.0;
            SettingHelper.Set_DanmuNotSubtitle(sw_DanmuNotSubtitle.IsOn);

        }

        private void PlaybackRateFlyout_Opening(object sender, object e)
        {
            isPlaybackRateFlyoutOpen = true;
            Window.Current.CoreWindow.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
            _PointerHideTime = 1;
        }

        private void PlaybackRateFlyout_Closed(object sender, object e)
        {
            isPlaybackRateFlyoutOpen = false;
            Window.Current.CoreWindow.PointerCursor = new CoreCursor(CoreCursorType.Arrow, 0);
            _PointerHideTime = 1;
        }

        private void slider_Rate_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (mediaElement?.MediaPlayer == null)
            {
                return;
            }
            mediaElement.MediaPlayer.PlaybackSession.PlaybackRate = slider_Rate.Value;
            if (mediaPlayer_audio != null)
            {
                mediaPlayer_audio.PlaybackSession.PlaybackRate = mediaPlayer.PlaybackSession.PlaybackRate;
            }
            SyncBasDanmakuPlaybackState();
            // 宿主时钟按 rate 外推，倍速变了必须重推，否则脚本时间轴永久漂移且不会自愈。
            SyncScriptDanmakuPlaybackState();
            SyncPositionDanmakuPlayback();
        }

        private void MTC_FullWindows(object sender, EventArgs e)
        {
            ApplicationView.GetForCurrentView().TryEnterFullScreenMode();
        }

        private void MTC_ExitFullWindows(object sender, EventArgs e)
        {
            ApplicationView.GetForCurrentView().ExitFullScreenMode();
        }

        private void menuitem_Capture_Click(object sender, RoutedEventArgs e)
        {
            CaptureVideo();
        }
        private async void CaptureVideo()
        {
            try
            {
                MTC.Visibility = Visibility.Collapsed;
                string fileName = DateTime.Now.ToString("yyyyMMddHHmmss") + ".jpg";
                StorageFolder applicationFolder = KnownFolders.PicturesLibrary;
                StorageFolder folder = await applicationFolder.CreateFolderAsync("bilibili UWP", CreationCollisionOption.OpenIfExists);
                StorageFile saveFile = await folder.CreateFileAsync(fileName, CreationCollisionOption.OpenIfExists);
                RenderTargetBitmap bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(mediaElement);
                var pixelBuffer = await bitmap.GetPixelsAsync();
                using (var fileStream = await saveFile.OpenAsync(FileAccessMode.ReadWrite))
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, fileStream);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                         (uint)bitmap.PixelWidth,
                         (uint)bitmap.PixelHeight,
                         DisplayInformation.GetForCurrentView().LogicalDpi,
                         DisplayInformation.GetForCurrentView().LogicalDpi,
                         pixelBuffer.ToArray());
                    await encoder.FlushAsync();
                }
                Utils.ShowMessageToast("截图已经保存至图片库");
                MTC.Visibility = Visibility.Visible;
            }
            catch (Exception)
            {
                Utils.ShowMessageToast("截图失败");
            }

        }

        private void MTC_Captured(object sender, EventArgs e)
        {
            CaptureVideo();
        }

        private void MTC_Tapped_1(object sender, TappedRoutedEventArgs e)
        {
            if (isPlaybackLocked) return;
            //控制栏的 Tapped 冒泡到 playerSurface 之前会先到这里，此刻还不知道这一下
            //有没有点在 BAS 弹幕的互动元素上，先登记，由 PlayerSurface_Tapped 统一决定
            mtcTapPendingToggle = true;
        }

        private void MTC_FastForward(object sender, double e)
        {
            if (mediaPlayer == null)
            {
                return;
            }

            var session = mediaPlayer.PlaybackSession;
            session.Position = PlaybackPosition.Clamp(session.Position.Add(TimeSpan.FromSeconds(e)), session.NaturalDuration);
        }




        private void sw_BoldDanmu_Toggled(object sender, RoutedEventArgs e)
        {
            if (danmu == null)
            {
                return;
            }
            danmu.DanmakuBold = sw_BoldDanmu.IsOn;
            SettingHelper.Set_BoldDanmu(sw_BoldDanmu.IsOn);
        }

        private async void menuitem_LocalDanmu_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Windows.Storage.Pickers.FileOpenPicker fileOpenPicker = new Windows.Storage.Pickers.FileOpenPicker();
                fileOpenPicker.FileTypeFilter.Add(".xml");
                var file = await fileOpenPicker.PickSingleFileAsync();
                if (file != null)
                {
                    var ls = await danmakuParse.ParseBiliBili(file);
                    AppendDanmakuPool(ls);
                }
            }
            catch (Exception)
            {
                Utils.ShowMessageToast("加载失败");
            }


        }

        private async void menuitem_tantan_Click(object sender, RoutedEventArgs e)
        {
            NSDanmaku.Controls.TantanDialog tantanDialog = new NSDanmaku.Controls.TantanDialog();
            tantanDialog.ReturnDanmakus += TantanDialog_ReturnDanmakus;
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
            hidePointerFlag = true;
            await tantanDialog.ShowAsync();
            hidePointerFlag = false;
        }

        private void MoreMenuFlyout_Opening(object sender, object e)
        {
#if DEBUG
            var visibility = SettingHelper.Get_EnableScriptDanmaku()
                ? Visibility.Visible
                : Visibility.Collapsed;
#else
            var visibility = Visibility.Collapsed;
#endif
            menuitem_LoadScriptDanmaku.Visibility = visibility;
            menuitem_LoadDemoScriptDanmaku.Visibility = visibility;
            menuitem_ClearScriptDanmaku.Visibility = visibility;
        }

        private async void menuitem_LoadScriptDanmaku_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                {
                    ViewMode = Windows.Storage.Pickers.PickerViewMode.List
                };
                picker.FileTypeFilter.Add(".json");
                var file = await picker.PickSingleFileAsync();
                if (file == null)
                {
                    return;
                }

                var items = await ScriptDanmakuService.LoadFromFileAsync(file);
                if (items.Count == 0)
                {
                    Utils.ShowMessageToast("文件中没有可用的脚本弹幕", 3000);
                    return;
                }

                SetScriptDanmakuPool(items);
                Utils.ShowMessageToast("已加载 " + items.Count + " 条代码弹幕", 3000);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载代码弹幕失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("加载代码弹幕失败", 3000);
            }
        }

        private void menuitem_LoadDemoScriptDanmaku_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var position = mediaPlayer?.PlaybackSession.Position.TotalSeconds ?? 0;
                var items = ScriptDanmakuService.GetBuiltInDemo(position);
                SetScriptDanmakuPool(items);
                Utils.ShowMessageToast("已加载内置示例代码弹幕", 3000);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("加载内置示例代码弹幕失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("加载代码弹幕失败", 3000);
            }
        }

        private void menuitem_ClearScriptDanmaku_Click(object sender, RoutedEventArgs e)
        {
            ClearScriptDanmaku(clearVideoInfo: false);
        }

        private void TantanDialog_ReturnDanmakus(object sender, List<NSDanmaku.Model.DanmakuModel> e)
        {
            AppendDanmakuPool(e);
        }

        private void Gridview_node_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ((ItemsWrapGrid)gridview_node.ItemsPanelRoot).ItemWidth = (e.NewSize.Width) / 2;
        }

        private void Gridview_node_ItemClick(object sender, ItemClickEventArgs e)
        {
            var clickItem = e.ClickedItem as Choices;
            ChangeNode(clickItem.node_id, clickItem.cid.ToString());
        }
        public async void ChangeNode(int node_id, string cid)
        {
            ClearBiliJumpAds();
            ClearBasDanmaku();
            ResetPositionDanmakuPool();
            ClearScriptDanmaku();
            var data = await interactionVideo.GetNodes(node_id);
            if (data == null)
            {
                Utils.ShowMessageToast("加载分支失败，请重试");
                return;
            }
            nodeInfo = data;
            gridview_node.ItemsSource = nodeInfo.edges?.choices;
            gv_story_list.ItemsSource = nodeInfo.story_list;
            settingStorylist = true;
            gv_story_list.SelectedItem = nodeInfo.story_list.FirstOrDefault(x => x.node_id == data.node_id);
            settingStorylist = false;
            playNow.Mid = cid;
            playNow.node_id = node_id;
            playNow.VideoTitle = data.title;
            gridview_node.Visibility = Visibility.Collapsed;
            var danmakuResult = await LoadCompleteDanmakuOrEmptyAsync(
                Convert.ToInt64(playNow.Aid),
                Convert.ToInt64(playNow.Mid),
                playNow.Duration);
            SetDanmakuPool(danmakuResult.Items);
            SetBasDanmakuPool(danmakuResult.BasItems);
            SetVideoScriptDanmakuPool(danmakuResult.ScriptItems);
            UpdateScriptDanmakuInfo(danmakuResult);
            danmu.ClearAll();
            var item = playNow;
            var quality = (cb_Quity.SelectedItem as QualityModel)?.qn ?? 64;
            await ChangeQualityAsync(item, quality, PlaybackRestoreState.ForContentChange());
            await LoadInteractiveDanmakuAsync(item);
        }



        bool settingStorylist = false;
        private void Gv_story_list_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (gv_story_list.SelectedItem == null || settingStorylist)
            {
                return;
            }

            var clickItem = gv_story_list.SelectedItem as StoryList;
            ChangeNode(clickItem.node_id, clickItem.cid.ToString());

        }

        private void DASHVideoCodec_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }
            if (!(sender is ComboBox comboBox)
                || !(comboBox.SelectedItem is ComboBoxItem item)
                || !int.TryParse(item.Tag?.ToString(), out var codecId))
            {
                return;
            }

            SettingHelper.Set_DASHVideoCodecPreference(codecId);
            Utils.ShowMessageToast("更改清晰度或重新加载生效");
        }

        private void SetDASHVideoCodecSelection(int codecId)
        {
            cb_DASHVideoCodec.SelectedIndex = codecId == 12 ? 1 : codecId == 13 ? 2 : 0;
        }

        private void DASHForceVideoCodec_Toggled(object sender, RoutedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }

            SettingHelper.Set_DASHForceVideoCodec(sw_DASHForceVideoCodec.IsOn);
            Utils.ShowMessageToast("更改清晰度或重新加载生效");
        }

        private void sw_ForceVideo_Toggled(object sender, RoutedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }

            SettingHelper.Set_ForceVideo(sw_ForceVideo.IsOn);
            LegacyPlayback.ForceSoftwareDecode = sw_ForceVideo.IsOn;
            Utils.ShowMessageToast("更改清晰度或重新加载生效");
        }

        private void Sw_UseDASH_Toggled(object sender, RoutedEventArgs e)
        {
            if (settingFlag)
            {
                return;
            }
            if (sw_UseDASH.IsOn && SystemHelper.GetSystemBuild() < 17763)
            {
                Utils.ShowMessageToast("系统版本1809以上才可以开启");
                sw_UseDASH.IsOn = false;
                return;
            }
            SettingHelper.Set_UseDASH(sw_UseDASH.IsOn);
            Utils.ShowMessageToast("更改清晰度或重新加载生效");
        }


        private void Sp_View_PaneClosed(SplitView sender, object args)
        {

        }

        private void Cb_SubtitleFont_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cb_SubtitleFont.SelectedItem == null)
            {
                return;
            }
            SettingHelper.Set_SubtitleFontFamily(cb_SubtitleFont.SelectedItem.ToString());
            MTC.SubTitleFontFamily = new FontFamily(cb_SubtitleFont.SelectedItem.ToString());
        }

        private void Cb_SubtitleColor_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (cb_SubtitleColor.SelectedItem == null)
            {
                return;
            }
            MTC.SubTitleColor = new SolidColorBrush(Utils.ToColor2((cb_SubtitleColor.SelectedItem as ComboBoxItem).Tag.ToString()));
            SettingHelper.Set_SubtitleColor((cb_SubtitleColor.SelectedItem as ComboBoxItem).Tag.ToString());
        }

        private void Slider_SubtitleSize_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (MTC == null)
            {
                return;
            }
            MTC.SubTitleFontSize = e.NewValue;
            SettingHelper.Set_SubtitleSize(e.NewValue);
        }

        private void Menuitem_SubtitleSetting_Click(object sender, RoutedEventArgs e)
        {
            sp_View.IsPaneOpen = true;
            grid_Setting.Visibility = Visibility.Collapsed;
            gv_play.Visibility = Visibility.Collapsed;
            gv_story_list.Visibility = Visibility.Collapsed;
            grid_DM.Visibility = Visibility.Collapsed;
            grid_Info.Visibility = Visibility.Collapsed;
            grid_Subtitle.Visibility = Visibility.Visible;
        }

        private void Slider_SubtitleTran_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (MTC == null)
            {
                return;
            }
            MTC.SubTitleBackground = new SolidColorBrush(Color.FromArgb(Convert.ToByte(e.NewValue * 255), 0, 0, 0));
            SettingHelper.Set_SubtitleBgTran(e.NewValue);
        }

        #region 播放器事件
        private async void mediaElement_MediaOpened(object sender, RoutedEventArgs e)
        {
            try
            {
                SetSystemMediaTransportControl();

                var record = SqlHelper.GetVideoWatchRecord(string.IsNullOrEmpty(playNow.episode_id) ? playNow.Mid : "ep" + playNow.episode_id);
                if (record != null && record.Post != 0)
                {
                    if (SettingHelper.Get_SkipToHistory())
                    {
                        var session = mediaElement.MediaPlayer.PlaybackSession;
                        session.Position = PlaybackPosition.Clamp(TimeSpan.FromSeconds(record.Post), session.NaturalDuration);
                    }
                    else
                    {
                        TimeSpan ts = new TimeSpan(0, 0, record.Post);
                        LastPost = record.Post;
                        btn_ViewPost.Content = "上次播放到" + ts.Hours.ToString("00") + ":" + ts.Minutes.ToString("00") + ":" + ts.Seconds.ToString("00");
                        btn_ViewPost.Visibility = Visibility.Visible;
                        await Task.Delay(5000);
                        btn_ViewPost.Visibility = Visibility.Collapsed;
                    }
                }


            }
            catch (Exception)
            {

            }

        }
        private async void mediaElement_MediaEnded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (cb_setting_1.IsChecked.Value)
                {
                    mediaElement.MediaPlayer.Play();
                    danmu.ClearAll();
                    return;
                }
                if (gv_play.SelectedIndex == gv_play.Items.Count - 1)
                {
                    if (playNow.isInteraction)
                    {
                        if (nodeInfo.edges != null)
                        {
                            if (nodeInfo.edges.choices.Count == 1)
                            {
                                ChangeNode(nodeInfo.edges.choices[0].node_id, nodeInfo.edges.choices[0].cid.ToString());
                            }
                            else
                            {
                                gridview_node.Visibility = Visibility.Visible;
                            }
                        }
                        else
                        {
                            Utils.ShowMessageToast("互动视频已结束，可点击右下角选择节点重新开始", 3000);
                        }

                    }
                    else
                    {
                        if (cb_setting_2.IsChecked.Value)
                        {
                            gv_play.SelectedIndex = 0;
                        }
                        else
                        {
                            Utils.ShowMessageToast("全部看完了", 3000);
                        }
                    }
                }
                else
                {
                    //mediaElement.MediaPlayer.PlaybackSession.();
                    Utils.ShowMessageToast("3秒后播放下一集", 3000);
                    await Task.Delay(3000);
                    //等待期间用户可能已退出播放页,不再继续播放下一集
                    if (_isExiting)
                    {
                        return;
                    }
                    gv_play.SelectedIndex += 1;
                }
            }
            catch (Exception)
            {
            }

        }
        private async void mediaElement_MediaFailed(object sender, ExceptionRoutedEventArgs e)
        {
            //if (e.ErrorMessage.Contains("SRC_NOT_SUPPORT"))
            //{
            //    await new MessageDialog("暂时无法播放此视频，请稍后再试").ShowAsync();
            //}
            //else
            //{
            //    await new MessageDialog("无法播放此视频" + e.ErrorMessage).ShowAsync();

            //}
            await new MessageDialog("无法播放此视频 ＞﹏＜ \r\n请尝试更换清晰度或者在播放设置中打开/关闭DASH").ShowAsync();
        }

        private void mediaElement_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
            _PointerHideTime = 1;
        }
        private void mediaElement_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
            _PointerHideTime = 1;
        }
        int _PointerHideTime = 1;
        private void Grid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
            _PointerHideTime = 1;
        }

        private async void PlayerSurface_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (isPlaybackLocked)
            {
                mtcTapPendingToggle = false;
                e.Handled = true;
                return;
            }
            var request = playbackRequestGate.Current;
            //无论走哪条分支都要消费掉，避免残留到下一次点击
            var toggleBar = mtcTapPendingToggle;
            mtcTapPendingToggle = false;

            if (IsTapFromPlayerOverlay(e.OriginalSource as DependencyObject))
            {
                return;
            }

            var scriptControl = scriptDanmakuControl;
            if (LoadDanmu && scriptControl != null && scriptControl.ActualWidth > 0 && scriptControl.ActualHeight > 0)
            {
                var point = e.GetPosition(scriptControl);
                if (await scriptControl.TryHandleTapAsync(point.X / scriptControl.ActualWidth, point.Y / scriptControl.ActualHeight))
                {
                    e.Handled = true;
                    return;
                }
            }
            if (_isExiting || isPlaybackLocked || !playbackRequestGate.IsCurrent(request)
                || !ReferenceEquals(scriptControl, scriptDanmakuControl)) return;

            //点在 BAS 弹幕的互动元素上时，这一下已经由弹幕自己处理（跳转/seek），
            //不能再顺手收起控制栏，否则播放器的单击效果会叠加到弹幕交互上
            var handledByBas = await TryHandleBasDanmakuTapAsync(e);
            if (!handledByBas && toggleBar && !_isExiting && !isPlaybackLocked && playbackRequestGate.IsCurrent(request))
            {
                MTC.HideOrShowMTC();
            }
        }

        /// <summary>
        /// 把这一下点击交给 BAS 弹幕判定是否落在可交互元素上。
        /// 返回 true 表示命中并已处理，调用方据此抑制播放器自身的单击行为
        /// </summary>
        private async Task<bool> TryHandleBasDanmakuTapAsync(TappedRoutedEventArgs e)
        {
            //控件只在开关打开时存在，关掉即销毁，因此这里只需判定控件即可
            if (!LoadDanmu || basDanmakuControl == null)
            {
                return false;
            }

            var width = basDanmakuControl.ActualWidth;
            var height = basDanmakuControl.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var point = e.GetPosition(basDanmakuControl);
            if (point.X < 0 || point.X > width || point.Y < 0 || point.Y > height)
            {
                return false;
            }

            return await basDanmakuControl.TryHandleTapAsync(point.X / width, point.Y / height);
        }

        private bool IsTapFromPlayerOverlay(DependencyObject source)
        {
            var current = source;
            while (current != null)
            {
                if (ReferenceEquals(current, interactiveDanmakuControl)
                    || ReferenceEquals(current, gridview_node)
                    || current is ButtonBase || current is RangeBase || current is Selector
                    || current is TextBox || current is PasswordBox)
                {
                    return true;
                }

                try
                {
                    current = VisualTreeHelper.GetParent(current);
                }
                catch (Exception)
                {
                    return false;
                }
            }

            return false;
        }

        private void PlayerSurface_PointerMoved(object sender, PointerRoutedEventArgs e) => ForwardScriptPointer("move", e);
        private void PlayerSurface_PointerPressed(object sender, PointerRoutedEventArgs e) => ForwardScriptPointer("down", e);
        private void PlayerSurface_PointerReleased(object sender, PointerRoutedEventArgs e) => ForwardScriptPointer("up", e);
        private void PlayerSurface_PointerExited(object sender, PointerRoutedEventArgs e) => ForwardScriptPointer("leave", e);
        private void PlayerSurface_PointerCanceled(object sender, PointerRoutedEventArgs e) => ForwardScriptPointer("cancel", e);

        private void ForwardScriptPointer(string action, PointerRoutedEventArgs e)
        {
            var control = scriptDanmakuControl;
            if (_isExiting || isPlaybackLocked || !LoadDanmu || control == null || control.ActualWidth <= 0 || control.ActualHeight <= 0
                || e.Pointer.PointerDeviceType != Windows.Devices.Input.PointerDeviceType.Mouse) return;
            var point = e.GetCurrentPoint(control);
            // 只转发左键，右键仍用于播放器菜单。
            if (action == "down" && !point.Properties.IsLeftButtonPressed) return;
            if (action == "up" && point.Properties.PointerUpdateKind != Windows.UI.Input.PointerUpdateKind.LeftButtonReleased) return;
            var x = point.Position.X / control.ActualWidth;
            var y = point.Position.Y / control.ActualHeight;
            // 子控件之间移动也会冒泡 PointerExited，不能把它当作离开整个舞台。
            if (action == "leave" && x >= 0 && x <= 1 && y >= 0 && y <= 1) return;
            if (IsTapFromPlayerOverlay(e.OriginalSource as DependencyObject)) action = "cancel";
            control.PushPointerEvent(action, x, y, e.Pointer.PointerId, point.Properties.IsLeftButtonPressed);
        }

        #endregion

        private void MTC_Video360Changed(object sender, bool e)
        {
            if (mediaPlayer.PlaybackSession.SphericalVideoProjection.FrameFormat == SphericalVideoFrameFormat.None)
            {
                mediaPlayer.PlaybackSession.SphericalVideoProjection.FrameFormat = SphericalVideoFrameFormat.Equirectangular;
            }
            mediaPlayer.PlaybackSession.SphericalVideoProjection.IsEnabled = e;
            if (e)
            {
                mediaPlayer.PlaybackSession.SphericalVideoProjection.ProjectionMode = SphericalVideoProjectionMode.Spherical;
                mediaPlayer.PlaybackSession.SphericalVideoProjection.HorizontalFieldOfViewInDegrees = 90;
            }

        }

        private void SetVolume(double volume)
        {
            if (volume >= 1)
                volume = 1;
            if (volume <= 0)
                volume = 0;
            mediaElement.MediaPlayer.Volume = volume;
            if (mediaPlayer_audio != null)
            {
                mediaPlayer_audio.Volume = volume;
            }
        }

        private async void MenuFlyoutItem_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ZXing.BarcodeWriter barcodeWriter = new ZXing.BarcodeWriter();
                barcodeWriter.Format = ZXing.BarcodeFormat.QR_CODE;
                barcodeWriter.Options = new ZXing.Common.EncodingOptions()
                {
                    Margin = 1,
                    Height = 200,
                    Width = 200
                };
                var data = barcodeWriter.Write("http://b23.tv/av" + playNow.Aid);
                Image imgQR = new Image()
                {
                    Width = 200
                };
                imgQR.Source = data;
                ContentDialog contentDialog = new ContentDialog()
                {
                    Title="手机续看",
                    Content = imgQR,
                    CloseButtonText = "关闭"
                };

                await ReportHistory(Convert.ToInt32(mediaElement.MediaPlayer.PlaybackSession.Position.TotalSeconds));
                await contentDialog.ShowAsync();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLog("创建二维码失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("创建二维码失败");
            }
        }
    }
}
