using System;
using System.IO;
using System.Linq;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.Media;
using Android.Media.Session;
using Android.Net.Wifi;
using Android.OS;

namespace HowlCast.Player.Droid
{
    /// <summary>Process-wide player objects shared by the activity and the service.</summary>
    public static class App
    {
        private static PlayerStore? store;
        private static PlayerEngine? engine;
        public static AndroidAudioSink Sink { get; } = new();

        public static PlayerStore Store(Context c) =>
            store ??= PlayerStore.Load(Path.Combine(c.FilesDir!.AbsolutePath, "howlcast-player.json"));

        public static PlayerEngine Engine(Context c)
        {
            if (engine != null) return engine;
            var s = Store(c);
            engine = new PlayerEngine(Sink) { PrebufferSeconds = s.BufferSeconds };
            engine.TitleChanged += t => { if (engine.Station != null && t.Length > 0) { s.AddHistory(engine.Station.Name, t); s.Save(); } };
            return engine;
        }
    }

    /// <summary>
    /// Foreground service that keeps the stream playing with the screen off, shows the
    /// notification, owns the media session (headset / lock-screen controls) and audio focus.
    /// </summary>
    [Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
    public sealed class PlayerService : Service
    {
        public const string ActionPlay = "howlcast.PLAY", ActionStop = "howlcast.STOP", ExtraStation = "station";
        private const int NotifyId = 4711;
        private const string ChannelId = "playback";

        private MediaSession? session;
        private WifiManager.WifiLock? wifiLock;
        private PowerManager.WakeLock? wakeLock;
        private AudioFocusRequestClass? focusRequest;
        private FocusListener? focusListener;
        private NoisyReceiver? noisy;
        private PlayerEngine? engine;
        private bool foreground;

        public override IBinder? OnBind(Intent? intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            engine = App.Engine(this);
            engine.Changed += OnEngineChanged;
            CreateChannel();
            session = new MediaSession(this, "HowlCastPlayer");
            session.SetCallback(new SessionCallback(this));
            session.Active = true;
            var wm = (WifiManager)GetSystemService(WifiService)!;
#pragma warning disable CA1422
            wifiLock = wm.CreateWifiLock(Build.VERSION.SdkInt >= BuildVersionCodes.Q ? Android.Net.WifiMode.FullLowLatency : Android.Net.WifiMode.FullHighPerf, "HowlCastPlayer");
#pragma warning restore CA1422
            var pm = (PowerManager)GetSystemService(PowerService)!;
            wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "HowlCastPlayer:stream");
            noisy = new NoisyReceiver(this);
            var filter = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu) RegisterReceiver(noisy, filter, ReceiverFlags.NotExported);
            else RegisterReceiver(noisy, filter);
        }

        public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
        {
            // Android requires startForeground() promptly after startForegroundService()
            GoForeground();
            switch (intent?.Action)
            {
                case ActionPlay:
                    var store = App.Store(this);
                    var id = intent.GetStringExtra(ExtraStation) ?? store.LastStationId;
                    var st = store.Stations.FirstOrDefault(s => s.Id == id);
                    if (st != null)
                    {
                        store.LastStationId = st.Id; store.Save();
                        RequestFocus();
                        AcquireLocks();
                        engine!.PrebufferSeconds = store.BufferSeconds;
                        engine.Play(st);
                    }
                    break;
                case ActionStop:
                    StopPlayback();
                    break;
            }
            return StartCommandResult.NotSticky;
        }

        internal void StopPlayback()
        {
            engine?.Stop();
            App.Store(this).Save();
            ReleaseLocks();
            AbandonFocus();
            if (foreground)
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.N) StopForeground(StopForegroundFlags.Remove);
#pragma warning disable CA1422
                else StopForeground(true);
#pragma warning restore CA1422
                foreground = false;
            }
            StopSelf();
        }

        public override void OnDestroy()
        {
            if (engine != null) engine.Changed -= OnEngineChanged;
            try { UnregisterReceiver(noisy); } catch { }
            session?.Release();
            ReleaseLocks();
            AbandonFocus();
            base.OnDestroy();
        }

        // ------------------------------------------------------------ notification & session
        private void CreateChannel()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;
            var ch = new NotificationChannel(ChannelId, "Playback", NotificationImportance.Low) { Description = "Shows the station that is playing" };
            ch.SetShowBadge(false);
            ((NotificationManager)GetSystemService(NotificationService)!).CreateNotificationChannel(ch);
        }

        private Notification BuildNotification()
        {
            var e = engine!;
            string station = e.Station?.Name ?? "HowlCast Player";
            string text = e.State == PlayerState.Playing ? (e.Title.Length > 0 ? e.Title : e.Headers?.Name ?? "") : e.Status;
            var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(PlayerService)).SetAction(ActionStop),
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
#pragma warning disable CA1422
            var b = Build.VERSION.SdkInt >= BuildVersionCodes.O ? new Notification.Builder(this, ChannelId) : new Notification.Builder(this);
#pragma warning restore CA1422
            b.SetSmallIcon(Android.Resource.Drawable.IcMediaPlay)
             .SetContentTitle(station)
             .SetContentText(text)
             .SetContentIntent(open)
             .SetOngoing(e.IsActive)
             .SetVisibility(NotificationVisibility.Public)
             .SetCategory(Notification.CategoryTransport)
             .AddAction(new Notification.Action.Builder(Icon.CreateWithResource(this, Android.Resource.Drawable.IcMenuCloseClearCancel), "Stop", stop).Build())
             .SetStyle(new Notification.MediaStyle().SetMediaSession(session!.SessionToken).SetShowActionsInCompactView(0));
            return b.Build();
        }

        private void GoForeground()
        {
            var n = BuildNotification();
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) StartForeground(NotifyId, n, ForegroundService.TypeMediaPlayback);
            else StartForeground(NotifyId, n);
            foreground = true;
        }

        private void OnEngineChanged(PlayerEngine e)
        {
            var st = e.State switch
            {
                PlayerState.Playing => PlaybackStateCode.Playing,
                PlayerState.Connecting or PlayerState.Buffering or PlayerState.Reconnecting => PlaybackStateCode.Buffering,
                PlayerState.Error => PlaybackStateCode.Error,
                _ => PlaybackStateCode.Stopped
            };
            try
            {
                session?.SetPlaybackState(new PlaybackState.Builder()
                    .SetActions(PlaybackState.ActionPlay | PlaybackState.ActionStop | PlaybackState.ActionPause | PlaybackState.ActionPlayPause)
                    .SetState(st, PlaybackState.PlaybackPositionUnknown, 1f).Build());
                session?.SetMetadata(new MediaMetadata.Builder()
                    .PutString(MediaMetadata.MetadataKeyTitle, e.Title.Length > 0 ? e.Title : e.Station?.Name ?? "")
                    .PutString(MediaMetadata.MetadataKeyArtist, e.Station?.Name ?? "")
                    .PutString(MediaMetadata.MetadataKeyAlbum, e.Headers?.Genre ?? "")
                    .Build());
                if (foreground && e.State != PlayerState.Stopped)
                    ((NotificationManager)GetSystemService(NotificationService)!).Notify(NotifyId, BuildNotification());
                if (e.State is PlayerState.Stopped or PlayerState.Error && foreground)
                    new Handler(Looper.MainLooper!).Post(StopPlayback);   // sleep timer, errors
            }
            catch { }
        }

        // ------------------------------------------------------------ audio focus, locks
        private void RequestFocus()
        {
            var am = (AudioManager)GetSystemService(AudioService)!;
            focusListener ??= new FocusListener(this);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                focusRequest = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                    .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!)
                    .SetOnAudioFocusChangeListener(focusListener)
                    .SetWillPauseWhenDucked(false)
                    .Build();
                am.RequestAudioFocus(focusRequest!);
            }
#pragma warning disable CA1422
            else am.RequestAudioFocus(focusListener, Android.Media.Stream.Music, AudioFocus.Gain);
#pragma warning restore CA1422
        }

        private void AbandonFocus()
        {
            var am = (AudioManager)GetSystemService(AudioService)!;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O) { if (focusRequest != null) am.AbandonAudioFocusRequest(focusRequest); }
#pragma warning disable CA1422
            else if (focusListener != null) am.AbandonAudioFocus(focusListener);
#pragma warning restore CA1422
        }

        private void AcquireLocks()
        {
            try { if (wifiLock is { IsHeld: false }) wifiLock.Acquire(); } catch { }
            try { if (wakeLock is { IsHeld: false }) wakeLock.Acquire(); } catch { }
        }

        private void ReleaseLocks()
        {
            try { if (wifiLock is { IsHeld: true }) wifiLock.Release(); } catch { }
            try { if (wakeLock is { IsHeld: true }) wakeLock.Release(); } catch { }
        }

        private sealed class FocusListener : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
        {
            private readonly PlayerService svc;
            public FocusListener(PlayerService s) { svc = s; }
            public void OnAudioFocusChange(AudioFocus focus)
            {
                switch (focus)
                {
                    case AudioFocus.Loss: svc.StopPlayback(); break;                      // another app started playing
                    case AudioFocus.LossTransient: App.Sink.Duck = 0f; break;            // phone call, voice assistant
                    case AudioFocus.LossTransientCanDuck: App.Sink.Duck = 0.25f; break;  // navigation prompt
                    case AudioFocus.Gain: App.Sink.Duck = 1f; break;
                }
            }
        }

        private sealed class NoisyReceiver : BroadcastReceiver
        {
            private readonly PlayerService svc;
            public NoisyReceiver(PlayerService s) { svc = s; }
            public override void OnReceive(Context? context, Intent? intent)
            {
                if (intent?.Action == AudioManager.ActionAudioBecomingNoisy) svc.StopPlayback(); // headphones unplugged
            }
        }

        private sealed class SessionCallback : MediaSession.Callback
        {
            private readonly PlayerService svc;
            public SessionCallback(PlayerService s) { svc = s; }
            public override void OnPlay()
            {
                var i = new Intent(svc, typeof(PlayerService)).SetAction(ActionPlay);
                svc.StartService(i);
            }
            public override void OnPause() => svc.StopPlayback();
            public override void OnStop() => svc.StopPlayback();
        }
    }
}
