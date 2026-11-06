using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Views;
using Android.Widget;
using Color = Android.Graphics.Color;

namespace HowlCast.Player.Droid
{
    [Activity(Label = "HowlCast Player", MainLauncher = true, Exported = true, Icon = "@mipmap/icon", RoundIcon = "@mipmap/icon",
        Theme = "@android:style/Theme.Material.NoActionBar", LaunchMode = LaunchMode.SingleTop,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
    // open .pls / .m3u links from the browser or other apps
    [IntentFilter(new[] { Intent.ActionView }, Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
        DataSchemes = new[] { "http", "https" }, DataMimeTypes = new[] { "audio/x-scpls", "audio/x-mpegurl", "audio/mpegurl", "application/vnd.apple.mpegurl", "application/xspf+xml" })]
    public sealed class MainActivity : Activity
    {
        internal static readonly Color Bg = Color.ParseColor("#121318"), Panel = Color.ParseColor("#1C1E25"), Panel2 = Color.ParseColor("#262933"),
            Text = Color.ParseColor("#E2E6EC"), Dim = Color.ParseColor("#8D94A3"), Orange = Color.ParseColor("#FF7800"), Blue = Color.ParseColor("#00A8FF"),
            Red = Color.ParseColor("#E64646"), Green = Color.ParseColor("#5FD35F");

        private PlayerStore store = null!;
        private PlayerEngine engine = null!;
        private TextView tvStation = null!, tvTitle = null!, tvStatus = null!, tvInfo = null!, tabStations = null!, tabHistory = null!, btnSleep = null!;
        private Button btnPlay = null!;
        private SeekBar volume = null!;
        private LevelMeter meter = null!;
        private ListView list = null!;
        private StationAdapter stationAdapter = null!;
        private HistoryAdapter historyAdapter = null!;
        private bool showHistory;
        private readonly Handler ui = new(Looper.MainLooper!);
        private int listeners = -1;
        private DateTime lastListenerPoll = DateTime.MinValue;
        private string? listenerFor;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            store = App.Store(this);
            engine = App.Engine(this);
            Window!.SetStatusBarColor(Bg);
            Window.SetNavigationBarColor(Bg);
            SetContentView(BuildUi());
            if (store.KeepScreenOn) Window.AddFlags(WindowManagerFlags.KeepScreenOn);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && CheckSelfPermission(Manifest.Permission.PostNotifications) != Permission.Granted)
                RequestPermissions(new[] { Manifest.Permission.PostNotifications }, 1);
            HandleIntent(Intent);
        }

        protected override void OnNewIntent(Intent? intent) { base.OnNewIntent(intent); HandleIntent(intent); }

        protected override void OnResume()
        {
            base.OnResume();
            engine.Changed += OnChanged;
            UpdateNowPlaying();
            ui.Post(Tick);
        }

        protected override void OnPause()
        {
            engine.Changed -= OnChanged;
            ui.RemoveCallbacksAndMessages(null);
            store.Save();
            base.OnPause();
        }

        private void OnChanged(PlayerEngine e) => RunOnUiThread(() =>
        {
            UpdateNowPlaying();
            if (showHistory) historyAdapter.NotifyDataSetChanged(); else stationAdapter.NotifyDataSetChanged();
        });

        /// <summary>10x a second: level meter, sleep countdown; every 30 s the listener count.</summary>
        private void Tick()
        {
            meter.Level = engine.State == PlayerState.Playing ? App.Sink.Level : 0;
            if (engine.SleepAt is DateTime sa) btnSleep.Text = "⏾ " + Math.Max(0, (int)Math.Ceiling((sa - DateTime.Now).TotalMinutes)) + " min";
            else if (btnSleep.Text != "⏾ Sleep") btnSleep.Text = "⏾ Sleep";
            if (engine.State == PlayerState.Playing && engine.Station != null && ((DateTime.Now - lastListenerPoll).TotalSeconds > 30 || listenerFor != engine.Station.Url))
            {
                lastListenerPoll = DateTime.Now; listenerFor = engine.Station.Url;
                var url = engine.Station.Url;
                Task.Run(async () =>
                {
                    int n = await ServerInfo.ListenersAsync(url, CancellationToken.None);
                    RunOnUiThread(() => { listeners = n; UpdateNowPlaying(); });
                });
            }
            ui.PostDelayed(Tick, 100);
        }

        // ================================================================ UI
        private int Dp(float v) => (int)(v * Resources!.DisplayMetrics!.Density + 0.5f);

        private static GradientDrawable Rounded(Color c, float radius, Color? stroke = null)
        {
            var d = new GradientDrawable();
            d.SetColor(c);
            d.SetCornerRadius(radius);
            if (stroke is Color s) d.SetStroke(2, s);
            return d;
        }

        private TextView Label(string text, float sp, Color color, bool bold = false)
        {
            var t = new TextView(this) { Text = text };
            t.SetTextColor(color);
            t.SetTextSize(Android.Util.ComplexUnitType.Sp, sp);
            if (bold) t.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            return t;
        }

        private View BuildUi()
        {
            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetBackgroundColor(Bg);
            root.SetPadding(Dp(14), Dp(10), Dp(14), Dp(6));

            // header
            var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            header.SetGravity(GravityFlags.CenterVertical);
            var logo = new ImageView(this);
            logo.SetImageResource(Resources!.GetIdentifier("icon", "mipmap", PackageName));
            header.AddView(logo, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(10) });
            var title = Label("HowlCast Player", 20, Text, true);
            header.AddView(title, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            var menu = Label("⋮", 26, Text, true);
            menu.SetPadding(Dp(14), 0, Dp(4), 0);
            menu.Click += (s, e) => ShowMenu(menu);
            header.AddView(menu);
            root.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) });

            // now playing card
            var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
            card.Background = Rounded(Panel, Dp(14), Color.ParseColor("#343846"));
            card.SetPadding(Dp(16), Dp(14), Dp(16), Dp(14));
            tvStation = Label("No station playing", 15, Orange, true);
            tvTitle = Label("Pick a station below", 21, Text, true);
            tvTitle.SetMaxLines(3);
            tvTitle.Ellipsize = TextUtils.TruncateAt.End;
            tvStatus = Label("", 13, Dim);
            tvInfo = Label("", 12.5f, Dim);
            meter = new LevelMeter(this);
            card.AddView(tvStation);
            card.AddView(tvTitle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(4) });
            card.AddView(tvStatus, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(6) });
            card.AddView(tvInfo);
            card.AddView(meter, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(8)) { TopMargin = Dp(10) });

            var controls = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            controls.SetGravity(GravityFlags.CenterVertical);
            btnPlay = new Button(this) { Text = "▶  PLAY" };
            btnPlay.SetTextColor(Color.Black);
            btnPlay.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
            btnPlay.Background = Rounded(Green, Dp(24));
            btnPlay.Click += (s, e) => TogglePlay();
            controls.AddView(btnPlay, new LinearLayout.LayoutParams(Dp(120), Dp(48)));
            var vol = Label("🔊", 18, Dim);
            vol.SetPadding(Dp(14), 0, Dp(2), 0);
            controls.AddView(vol);
            volume = new SeekBar(this) { Max = 100, Progress = (int)(App.Sink.Volume * 100) };
            volume.ProgressChanged += (s, e) => { if (e.FromUser) App.Sink.Volume = e.Progress / 100f; };
            controls.AddView(volume, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            btnSleep = Label("⏾ Sleep", 13, Text);
            btnSleep.SetPadding(Dp(10), Dp(10), Dp(4), Dp(10));
            btnSleep.Click += (s, e) => SleepDialog();
            controls.AddView(btnSleep);
            card.AddView(controls, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(12) });
            root.AddView(card);

            // tabs
            var tabs = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            tabs.SetGravity(GravityFlags.CenterVertical);
            tabStations = Tab("STATIONS", () => ShowTab(false));
            tabHistory = Tab("SONG HISTORY", () => ShowTab(true));
            tabs.AddView(tabStations);
            tabs.AddView(tabHistory, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = Dp(8) });
            tabs.AddView(new View(this), new LinearLayout.LayoutParams(0, 1, 1));
            var add = new Button(this) { Text = "＋ ADD" };
            add.SetTextColor(Color.Black);
            add.Background = Rounded(Orange, Dp(18));
            add.Click += (s, e) => { if (showHistory) ClearHistory(); else AddMenu(add); };
            tabs.AddView(add, new LinearLayout.LayoutParams(Dp(96), Dp(38)));
            this.addButton = add;
            root.AddView(tabs, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(14), BottomMargin = Dp(8) });

            // list
            list = new ListView(this) { DividerHeight = Dp(6) };
            list.Divider = new ColorDrawable(Color.Transparent);
            list.SetSelector(Android.Resource.Color.Transparent);
            stationAdapter = new StationAdapter(this);
            historyAdapter = new HistoryAdapter(this);
            list.Adapter = stationAdapter;
            list.ItemClick += (s, e) => { if (!showHistory) Play(stationAdapter[e.Position]); };
            list.ItemLongClick += (s, e) =>
            {
                if (showHistory) CopyText(historyAdapter[e.Position].Title);
                else StationMenu(stationAdapter[e.Position]);
            };
            root.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
            var foot = Label("(C) 2026 Robert Wolfe & Lone Wolfe Software · brinkbbs.org", 10.5f, Dim);
            foot.Gravity = GravityFlags.Center;
            root.AddView(foot, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(4) });
            ShowTab(false);
            return root;
        }

        private Button addButton = null!;

        private TextView Tab(string text, Action click)
        {
            var t = Label(text, 13, Text, true);
            t.SetPadding(Dp(14), Dp(8), Dp(14), Dp(8));
            t.Click += (s, e) => click();
            return t;
        }

        private void ShowTab(bool history)
        {
            showHistory = history;
            tabStations.Background = Rounded(history ? Panel : Panel2, Dp(16), history ? null : Blue);
            tabHistory.Background = Rounded(history ? Panel2 : Panel, Dp(16), history ? Blue : null);
            list.Adapter = history ? historyAdapter : stationAdapter;
            addButton.Text = history ? "CLEAR" : "＋ ADD";
            if (history) historyAdapter.NotifyDataSetChanged(); else stationAdapter.NotifyDataSetChanged();
        }

        private void UpdateNowPlaying()
        {
            var e = engine;
            bool active = e.IsActive && e.State != PlayerState.Stopped && e.State != PlayerState.Error;
            tvStation.Text = e.Station?.Name ?? "No station playing";
            tvTitle.Text = e.Title.Length > 0 ? e.Title : active ? (e.Headers?.Name is { Length: > 0 } n ? n : "…") : "Pick a station below";
            tvStatus.Text = e.State switch
            {
                PlayerState.Playing => "● Playing",
                PlayerState.Stopped => e.Status == "Sleep timer" ? "Stopped by the sleep timer" : "",
                _ => e.Status
            };
            tvStatus.SetTextColor(e.State switch { PlayerState.Playing => Green, PlayerState.Error => Red, PlayerState.Reconnecting => Orange, _ => Dim });
            var bits = new List<string>();
            if (e.Headers?.Genre is { Length: > 0 } g) bits.Add(g);
            if (e.Format != null && active) bits.Add(e.Format.ToString());
            if (listeners >= 0 && active) bits.Add($"{listeners} listener{(listeners == 1 ? "" : "s")}");
            tvInfo.Text = string.Join("  ·  ", bits);
            btnPlay.Text = active ? "■  STOP" : "▶  PLAY";
            btnPlay.Background = Rounded(active ? Red : Green, Dp(24));
            btnPlay.SetTextColor(active ? Color.White : Color.Black);
        }

        // ================================================================ actions
        private void TogglePlay()
        {
            if (engine.IsActive && engine.State != PlayerState.Stopped) { StopService(); return; }
            var st = store.Stations.FirstOrDefault(s => s.Id == store.LastStationId) ?? store.Sorted().FirstOrDefault();
            if (st != null) Play(st);
        }

        internal void Play(Station st)
        {
            listeners = -1;
            var i = new Intent(this, typeof(PlayerService)).SetAction(PlayerService.ActionPlay).PutExtra(PlayerService.ExtraStation, st.Id);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O) StartForegroundService(i); else StartService(i);
            stationAdapter.NotifyDataSetChanged();
        }

        private void StopService()
        {
            StartService(new Intent(this, typeof(PlayerService)).SetAction(PlayerService.ActionStop));
        }

        private void HandleIntent(Intent? intent)
        {
            if (intent?.Action != Intent.ActionView || intent.Data == null) return;
            string url = intent.Data.ToString()!;
            var st = store.Stations.FirstOrDefault(s => s.Url == url);
            if (st == null)
            {
                st = new Station { Name = intent.Data.Host ?? "New station", Url = url };
                store.Stations.Add(st); store.Save();
            }
            Play(st);
        }

        private void ShowMenu(View anchor)
        {
            var p = new PopupMenu(this, anchor);
            p.Menu!.Add(0, 1, 0, "Add a station");
            p.Menu.Add(0, 2, 0, "Find stations on a server");
            p.Menu.Add(0, 3, 0, $"Start-up buffer: {store.BufferSeconds} s");
            p.Menu.Add(0, 4, 0, (store.KeepScreenOn ? "✓ " : "") + "Keep the screen on");
            p.Menu.Add(0, 5, 0, "Sleep timer");
            p.Menu.Add(0, 6, 0, "About");
            p.MenuItemClick += (s, e) =>
            {
                switch (e.Item!.ItemId)
                {
                    case 1: EditStation(null); break;
                    case 2: DiscoverDialog(); break;
                    case 3: BufferDialog(); break;
                    case 4:
                        store.KeepScreenOn = !store.KeepScreenOn; store.Save();
                        if (store.KeepScreenOn) Window!.AddFlags(WindowManagerFlags.KeepScreenOn); else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
                        break;
                    case 5: SleepDialog(); break;
                    case 6: About(); break;
                }
            };
            p.Show();
        }

        private void AddMenu(View anchor)
        {
            var p = new PopupMenu(this, anchor);
            p.Menu!.Add(0, 1, 0, "Enter a stream address");
            p.Menu.Add(0, 2, 0, "Find stations on a server");
            p.MenuItemClick += (s, e) => { if (e.Item!.ItemId == 1) EditStation(null); else DiscoverDialog(); };
            p.Show();
        }

        private EditText Field(LinearLayout parent, string label, string value, InputTypes type = InputTypes.ClassText)
        {
            var l = Label(label, 12, Dim);
            parent.AddView(l);
            var ed = new EditText(this) { Text = value, InputType = type };
            ed.SetTextColor(Text);
            ed.SetSingleLine(true);
            parent.AddView(ed, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });
            return ed;
        }

        private LinearLayout DialogBody()
        {
            var body = new LinearLayout(this) { Orientation = Orientation.Vertical };
            body.SetPadding(Dp(22), Dp(10), Dp(22), 0);
            return body;
        }

        private AlertDialog.Builder Dialog(string title) =>
            new AlertDialog.Builder(this, Android.Resource.Style.ThemeMaterialDialogAlert)!.SetTitle(title)!;

        internal void EditStation(Station? st)
        {
            var body = DialogBody();
            var name = Field(body, "Station name", st?.Name ?? "");
            var url = Field(body, "Stream address (http://server:8000/stream, or a .pls / .m3u link)", st?.Url ?? "http://", InputTypes.ClassText | InputTypes.TextVariationUri);
            var genre = Field(body, "Genre (optional)", st?.Genre ?? "");
            Dialog(st == null ? "Add a station" : "Edit station")
                .SetView(body)!
                .SetPositiveButton(st == null ? "Add" : "Save", (s, e) =>
                {
                    string u = url.Text!.Trim();
                    if (!u.Contains("://")) u = "http://" + u;
                    if (!Uri.TryCreate(u, UriKind.Absolute, out _)) { Toast.MakeText(this, "That is not a valid address", ToastLength.Long)!.Show(); return; }
                    var target = st ?? new Station();
                    target.Name = name.Text!.Trim().Length > 0 ? name.Text.Trim() : new Uri(u).Host;
                    target.Url = u; target.Genre = genre.Text!.Trim();
                    if (st == null) store.Stations.Add(target);
                    store.Save(); stationAdapter.NotifyDataSetChanged();
                })!
                .SetNegativeButton("Cancel", (s, e) => { })!
                .Show();
        }

        internal void StationMenu(Station st)
        {
            var items = new[] { "Play", st.Favorite ? "Remove from favorites" : "Add to favorites", "Edit", "Copy stream address", "Delete" };
            Dialog(st.Name).SetItems(items, (s, e) =>
            {
                switch (e.Which)
                {
                    case 0: Play(st); break;
                    case 1: st.Favorite = !st.Favorite; store.Save(); stationAdapter.NotifyDataSetChanged(); break;
                    case 2: EditStation(st); break;
                    case 3: CopyText(st.Url); break;
                    case 4:
                        Dialog("Delete " + st.Name + "?").SetPositiveButton("Delete", (a, b) =>
                        {
                            if (engine.Station == st && engine.IsActive) StopService();
                            store.Stations.Remove(st); store.Save(); stationAdapter.NotifyDataSetChanged();
                        })!.SetNegativeButton("Cancel", (a, b) => { })!.Show();
                        break;
                }
            })!.Show();
        }

        private void DiscoverDialog()
        {
            var body = DialogBody();
            var addr = Field(body, "Server address, e.g. 192.168.1.10:8000 or radio.example.com:8000", "", InputTypes.ClassText | InputTypes.TextVariationUri);
            body.AddView(Label("Works with HowlCast Server, SHOUTcast v2 and Icecast 2.", 12, Dim));
            Dialog("Find stations on a server").SetView(body)!
                .SetPositiveButton("Search", (s, e) =>
                {
                    string a = addr.Text!.Trim();
                    if (a.Length == 0) return;
                    var progress = Toast.MakeText(this, "Asking " + a + " ...", ToastLength.Short)!;
                    progress.Show();
                    Task.Run(async () =>
                    {
                        try
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                            var found = await ServerInfo.DiscoverAsync(a, cts.Token);
                            RunOnUiThread(() => ShowFound(found));
                        }
                        catch (Exception ex) { RunOnUiThread(() => Toast.MakeText(this, "Could not reach the server: " + ex.Message, ToastLength.Long)!.Show()); }
                    });
                })!
                .SetNegativeButton("Cancel", (s, e) => { })!
                .Show();
        }

        private void ShowFound(List<ServerInfo.DiscoveredStream> found)
        {
            var labels = found.Select(f => (f.Name.Length > 0 ? f.Name : f.Url) + (f.Bitrate > 0 ? $"  ·  {f.Bitrate}k" : "") +
                                           (f.Listeners >= 0 ? $"  ·  {f.Listeners} listening" : "") + (f.Up ? "" : "  (offline)") +
                                           (f.Title.Length > 0 ? "\n♪ " + f.Title : "")).ToArray();
            var chosen = new bool[found.Count];
            Dialog($"{found.Count} stream(s) found")
                .SetMultiChoiceItems(labels, chosen, (s, e) => chosen[e.Which] = e.IsChecked)!
                .SetPositiveButton("Add selected", (s, e) =>
                {
                    int n = 0;
                    for (int i = 0; i < found.Count; i++)
                    {
                        if (!chosen[i] || store.Stations.Any(x => x.Url == found[i].Url)) continue;
                        store.Stations.Add(new Station { Name = found[i].Name.Length > 0 ? found[i].Name : new Uri(found[i].Url).Host, Url = found[i].Url, Genre = found[i].Genre });
                        n++;
                    }
                    store.Save(); stationAdapter.NotifyDataSetChanged();
                    Toast.MakeText(this, $"{n} station(s) added", ToastLength.Short)!.Show();
                })!
                .SetNegativeButton("Cancel", (s, e) => { })!
                .Show();
        }

        private void SleepDialog()
        {
            var opts = new[] { "Off", "15 minutes", "30 minutes", "45 minutes", "60 minutes", "90 minutes", "2 hours" };
            var mins = new[] { 0, 15, 30, 45, 60, 90, 120 };
            Dialog("Sleep timer").SetItems(opts, (s, e) =>
            {
                engine.SleepAt = mins[e.Which] == 0 ? null : DateTime.Now.AddMinutes(mins[e.Which]);
                Toast.MakeText(this, mins[e.Which] == 0 ? "Sleep timer off" : $"Playback stops in {opts[e.Which]}", ToastLength.Short)!.Show();
            })!.Show();
        }

        private void BufferDialog()
        {
            var opts = new[] { "1 second (fast start)", "3 seconds (default)", "5 seconds", "10 seconds (weak mobile signal)" };
            var secs = new[] { 1, 3, 5, 10 };
            Dialog("Start-up buffer").SetItems(opts, (s, e) => { store.BufferSeconds = secs[e.Which]; engine.PrebufferSeconds = secs[e.Which]; store.Save(); })!.Show();
        }

        private void ClearHistory()
        {
            Dialog("Clear the song history?").SetPositiveButton("Clear", (s, e) => { store.History.Clear(); store.Save(); historyAdapter.NotifyDataSetChanged(); })!
                .SetNegativeButton("Cancel", (s, e) => { })!.Show();
        }

        private void CopyText(string text)
        {
            var cm = (Android.Content.ClipboardManager)GetSystemService(ClipboardService)!;
            cm.PrimaryClip = ClipData.NewPlainText("HowlCast", text);
            Toast.MakeText(this, "Copied", ToastLength.Short)!.Show();
        }

        private void About()
        {
            string ver = PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName ?? "1.0";
            Dialog("HowlCast Player " + ver).SetMessage(
                "Internet radio player for HowlCast Server, SHOUTcast and Icecast stations (MP3 and AAC).\n\n" +
                "(C)opyright 2026 by Robert Wolfe & Lone Wolfe Software.\n\n" +
                "Program Written by Robert Wolfe <rwolfe@twc.com>\nSupport BBS - <http://brinkbbs.org>")!
                .SetPositiveButton("OK", (s, e) => { })!.Show();
        }

        // ================================================================ list adapters
        private sealed class StationAdapter : BaseAdapter<Station>
        {
            private readonly MainActivity a;
            private List<Station> items = new();
            public StationAdapter(MainActivity a) { this.a = a; Refresh(); }
            private void Refresh() => items = a.store.Sorted().ToList();
            public override void NotifyDataSetChanged() { Refresh(); base.NotifyDataSetChanged(); }
            public override Station this[int position] => items[position];
            public override int Count => items.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var st = items[position];
                var row = new LinearLayout(a) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical);
                bool playing = a.engine.Station?.Id == st.Id && a.engine.IsActive && a.engine.State != PlayerState.Stopped;
                row.Background = Rounded(playing ? Panel2 : Panel, a.Dp(10), playing ? Orange : null);
                row.SetPadding(a.Dp(12), a.Dp(10), a.Dp(12), a.Dp(10));
                var star = a.Label(st.Favorite ? "★" : "☆", 20, st.Favorite ? Orange : Dim);
                star.SetPadding(0, 0, a.Dp(12), 0);
                star.Click += (s, e) => { st.Favorite = !st.Favorite; a.store.Save(); NotifyDataSetChanged(); };
                row.AddView(star);
                var col = new LinearLayout(a) { Orientation = Orientation.Vertical };
                var name = a.Label(st.Name, 16, Text, true);
                name.SetSingleLine(true); name.Ellipsize = TextUtils.TruncateAt.End;
                var sub = a.Label((st.Genre.Length > 0 ? st.Genre + "  ·  " : "") + st.Url, 12, Dim);
                sub.SetSingleLine(true); sub.Ellipsize = TextUtils.TruncateAt.Middle;
                col.AddView(name); col.AddView(sub);
                row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
                if (playing) row.AddView(a.Label("♪", 20, Orange, true));
                return row;
            }
        }

        private sealed class HistoryAdapter : BaseAdapter<HistoryItem>
        {
            private readonly MainActivity a;
            public HistoryAdapter(MainActivity a) { this.a = a; }
            public override HistoryItem this[int position] => a.store.History[position];
            public override int Count => a.store.History.Count;
            public override long GetItemId(int position) => position;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var h = a.store.History[position];
                var row = new LinearLayout(a) { Orientation = Orientation.Vertical };
                row.Background = Rounded(Panel, a.Dp(10));
                row.SetPadding(a.Dp(12), a.Dp(8), a.Dp(12), a.Dp(8));
                var t = a.Label(h.Title, 15, Text, true);
                t.SetMaxLines(2); t.Ellipsize = TextUtils.TruncateAt.End;
                row.AddView(t);
                string when = h.Time.Date == DateTime.Today ? h.Time.ToString("t") : h.Time.ToString("g");
                row.AddView(a.Label($"{when}  ·  {h.Station}", 12, Dim));
                return row;
            }
        }
    }

    /// <summary>Horizontal output level bar with peak hold.</summary>
    public sealed class LevelMeter : View
    {
        private float level, peak; private DateTime peakTime;
        private readonly Paint bg = new() { Color = Color.ParseColor("#0B0C0F") }, fill = new() { AntiAlias = true }, pk = new() { Color = Color.White };
        public LevelMeter(Context c) : base(c) { }

        public float Level
        {
            set
            {
                level = value;
                if (value >= peak || (DateTime.Now - peakTime).TotalSeconds > 1.2) { peak = value; peakTime = DateTime.Now; }
                Invalidate();
            }
        }

        protected override void OnDraw(Canvas canvas)
        {
            float w = Width, h = Height;
            canvas.DrawRoundRect(0, 0, w, h, h / 2, h / 2, bg);
            float f = ToFrac(level) * w;
            fill.SetShader(new LinearGradient(0, 0, w, 0, new int[] { MainActivity.Green.ToArgb(), Color.Gold.ToArgb(), MainActivity.Red.ToArgb() }, new float[] { 0f, 0.75f, 1f }, Shader.TileMode.Clamp!));
            if (f > 1) canvas.DrawRoundRect(0, 0, f, h, h / 2, h / 2, fill);
            float p = ToFrac(peak) * w;
            if (p > 2) canvas.DrawRect(p - 2, 0, p, h, pk);
        }

        private static float ToFrac(float v) => v <= 0.0001f ? 0 : Math.Clamp((float)((20 * Math.Log10(v) + 42) / 42), 0, 1);
    }
}
