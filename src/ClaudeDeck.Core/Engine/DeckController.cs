using ClaudeDeck.Core.Config;
using ClaudeDeck.Core.Device;
using ClaudeDeck.Core.Model;
using ClaudeDeck.Core.Platform;
using ClaudeDeck.Core.Rendering;
using ClaudeDeck.Core.Usage;
using ClaudeDeck.Core.Util;

namespace ClaudeDeck.Core.Engine;

/// <summary>
/// Chef d'orchestre : compose les 6 touches à partir de l'état, les rend, les pousse au Stream Deck
/// (et à l'aperçu web), gère la luminosité et les appuis.
///
/// Disposition (Stream Deck Mini, 3 × 2) :
///   [session] [session] [session]
///   [5 h    ] [7 jours] [API    ]
/// </summary>
public sealed class DeckController : IDisposable
{
    public const int KeyCount = 6;
    public const int SessionSlots = 3;
    public const int KeyFiveHour = 3, KeySevenDay = 4, KeyBottomRight = 5;

    private readonly SessionTracker _sessions;
    private readonly PlanUsageStore _plan;
    private readonly UsageService? _usage;
    private readonly ConfigStore _config;
    private readonly DeviceManager? _devices;
    private readonly IPlatformServices _platform;
    private readonly TimeProvider _time;
    private readonly KeyRenderer _renderer = new();
    private readonly KeyViewBuilder _builder = new();
    private readonly LogoImageCache _logos = new(80);
    private readonly WorkingAnimationCache _animations = new();
    private readonly SlotAllocator _slots = new(SessionSlots);
    private readonly object _gate = new();

    private readonly KeyView?[] _lastViews = new KeyView?[KeyCount];
    private readonly KeyImage[] _images = new KeyImage[KeyCount];
    private readonly SessionSnapshot?[] _slotSessions = new SessionSnapshot?[SessionSlots];
    private Timer? _tick;
    private Timer? _sweep;
    private int _ticking;
    private DeviceWriter? _writer;
    private DateTimeOffset _lastActivity;
    private DateTimeOffset _testPatternUntil = DateTimeOffset.MinValue;
    private StartupAnimation? _intro;
    private DateTimeOffset _introStart;
    private bool _introPending = true;
    private bool _locked;
    private int _appliedBrightness = -1;

    public DeckController(SessionTracker sessions, PlanUsageStore plan, UsageService? usage, ConfigStore config,
        DeviceManager? devices, IPlatformServices platform, TimeProvider? time = null)
    {
        _sessions = sessions;
        _plan = plan;
        _usage = usage;
        _config = config;
        _devices = devices;
        _platform = platform;
        _time = time ?? TimeProvider.System;
        _lastActivity = _time.GetUtcNow();

        var blank = KeyImage.Solid(_renderer.Size, 0, 0, 0);
        for (var i = 0; i < KeyCount; i++) _images[i] = blank;

        _sessions.Changed += () => _lastActivity = _time.GetUtcNow();

        if (_devices is not null)
        {
            _devices.Connected += OnDeviceConnected;
            _devices.DisconnectedEvent += OnDeviceDisconnected;
            _devices.KeyStateChanged += (key, pressed) => { if (pressed) Press(key); };
        }
    }

    /// <summary>Incrémenté à chaque changement d'image (aperçu web).</summary>
    public long Version { get; private set; }

    public string DeviceStatus => _devices?.Current?.Description ?? "Stream Deck non détecté";
    public bool DeviceConnected => _devices?.Current is not null;

    public event Action? DeviceStatusChanged;

    public KeyImage GetImage(int key)
    {
        lock (_gate) return _images[key];
    }

    public void Start()
    {
        var fps = Math.Clamp(_config.Current.Display.AnimationFps, 1, 30);
        _tick = new Timer(_ => Tick(), null, 0, 1000 / fps);
        if (_devices is null) PlayStartupOnce(); // sinon : à la première connexion du Stream Deck
        _sweep = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
    }

    private bool PlayStartupOnce()
    {
        if (!_introPending) return false;
        _introPending = false;
        if (!_config.Current.Display.StartupAnimation) return false;
        PlayStartupAnimation();
        return true;
    }

    /// <summary>Joue l'animation de démarrage sur les six touches, puis revient à l'affichage normal.</summary>
    public void PlayStartupAnimation()
    {
        lock (_gate)
        {
            _introStart = _lastActivity = _time.GetUtcNow();
            _intro ??= new StartupAnimation();
        }
        _tick?.Change(0, 1000 / StartupFps);
    }

    private const int StartupFps = 20;

    private bool IntroRunning
    {
        get { lock (_gate) return _intro is not null; }
    }

    private void EndIntro()
    {
        lock (_gate)
        {
            if (_intro is null) return;
            _intro = null; // tracés libérés par le ramasse-miettes : un rendu peut encore être en cours
            Array.Clear(_lastViews); // tout redessiner au prochain passage
        }
        _tick?.Change(0, 1000 / Math.Clamp(_config.Current.Display.AnimationFps, 1, 30));
    }

    /// <summary>Une image de l'animation de démarrage. Faux si elle est terminée (ou absente).</summary>
    private bool TickIntro(DateTimeOffset now, DeckConfig cfg)
    {
        StartupAnimation? intro;
        double ms;
        lock (_gate)
        {
            intro = _intro;
            ms = (now - _introStart).TotalMilliseconds;
        }
        if (intro is null) return false;
        if (ms is < 0 or >= StartupAnimation.DurationMs)
        {
            EndIntro();
            return false;
        }
        try
        {
            var live = ms < StartupAnimation.HandoverMs ? null : BuildViews(now, cfg).Select(_renderer.Render).ToArray();
            var frame = intro.Render(ms, live);
            for (var k = 0; k < KeyCount; k++)
            {
                lock (_gate)
                {
                    if (frame[k].Hash == _images[k].Hash) continue;
                    _images[k] = frame[k];
                }
                _writer?.Submit(k, frame[k]);
            }
            Version++;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Animation de démarrage", ex);
            EndIntro();
            return false;
        }
    }

    /// <summary>Affiche la mire de test pendant quelques secondes (vérification de l'orientation).</summary>
    public void ShowTestPattern(TimeSpan duration)
    {
        _testPatternUntil = _time.GetUtcNow() + duration;
        _lastActivity = _time.GetUtcNow();
    }

    /// <summary>Session Windows verrouillée : écran éteint si l'option est active.</summary>
    public void SetLocked(bool locked)
    {
        _locked = locked;
        if (!locked) _lastActivity = _time.GetUtcNow();
    }

    /// <summary>Appui sur une touche (physique ou depuis l'aperçu web).</summary>
    public void Press(int key)
    {
        var now = _time.GetUtcNow();
        var wasDimmed = IsDimmed(now);
        _lastActivity = now;

        // La touche logo est un lanceur explicite : elle agit même si l'écran était en veille.
        var display = _config.Current.Display;
        if (key == KeyBottomRight && display.BottomRightKey == BottomRightKeys.Logo)
        {
            LaunchLogoUrl(display);
            return;
        }

        if (IntroRunning)
        {
            EndIntro(); // Un appui passe l'animation, sans agir sur une session pas encore visible.
            return;
        }

        if (wasDimmed) return; // Le premier appui réveille seulement l'écran.

        if (key < SessionSlots)
        {
            SessionSnapshot? s;
            lock (_gate) s = _slotSessions[key];
            if (s is null) return;
            try
            {
                _platform.FocusSession(s);
            }
            catch (Exception ex)
            {
                Log.Error("Mise au premier plan", ex);
            }
            _sessions.Acknowledge(s.Id);
        }
        else if (key != KeyBottomRight || _config.Current.Display.BottomRightKey == BottomRightKeys.Api)
        {
            _usage?.RefreshNow();
        }
    }

    private void LaunchLogoUrl(DisplayConfig display)
    {
        var url = display.LogoUrl?.Trim();
        if (string.IsNullOrEmpty(url)) return;
        if (!BrowserLauncher.IsWebUrl(url))
        {
            Log.Warn($"Adresse du logo ignorée (http/https uniquement) : {url}");
            return;
        }
        try
        {
            _platform.OpenInBrowser(url, display.LogoUrlNewWindow);
        }
        catch (Exception ex)
        {
            Log.Error($"Ouverture de {url}", ex);
        }
    }

    private void Sweep()
    {
        try
        {
            _sessions.DoneFadeAfter = TimeSpan.FromMinutes(Math.Max(0, _config.Current.Display.DoneFadeMinutes));
            _sessions.Sweep(c =>
            {
                try { return _platform.IsAlive(c); }
                catch { return true; }
            });
            // Modèle réellement utilisé, lu dans le transcript (l'extension VS Code n'a pas de status line).
            _sessions.RefreshFromTranscripts(TranscriptModelReader.Read);
            RefreshTitles();
        }
        catch (Exception ex)
        {
            Log.Error("Maintenance des sessions", ex);
        }
    }

    private int _listing;
    private string _lastTwins = "";
    private DateTimeOffset _nextListing = DateTimeOffset.MinValue;

    /// <summary>
    /// Plusieurs conversations dans un même dossier : demande leurs titres à <c>claude agents --json</c>, dès que ces
    /// conversations changent puis chaque minute. Hors de ce cas, aucun programme n'est lancé.
    /// </summary>
    private void RefreshTitles()
    {
        var twins = _sessions.Snapshot().GroupBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        var client = twins.Select(s => s.Client).FirstOrDefault(c => c is not null);
        if (client is null) return;

        var now = _time.GetUtcNow();
        var key = string.Join(',', twins.Select(s => s.Id).Order(StringComparer.Ordinal));
        if (key == _lastTwins && now < _nextListing) return;
        if (Interlocked.Exchange(ref _listing, 1) == 1) return;
        var changed = key != _lastTwins;
        _lastTwins = key;
        _nextListing = now + TimeSpan.FromMinutes(1);
        Task.Run(() =>
        {
            try
            {
                var running = RunningSession.Parse(_platform.ListClaudeSessions(client));
                if (running is not null) _sessions.ApplyRunningSessions(running);
                if (!changed) return;
                Log.Info(running is null
                    ? "« claude agents --json » indisponible : les conversations d'un même dossier gardent le même nom"
                    : $"claude agents : {running.Count} session(s) ; même dossier : " + string.Join(", ", twins.Select(t =>
                        $"{t.Id}={(running.FirstOrDefault(r => r.SessionId == t.Id) is { } r ? r.Title is null ? "sans titre" : "titrée" : "absente")}")));
            }
            catch (Exception ex)
            {
                Log.Warn($"claude agents --json : {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _listing, 0);
            }
        });
    }

    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var cfg = _config.Current;
            var now = _time.GetUtcNow();
            _builder.StaleAfter = TimeSpan.FromMinutes(Math.Max(1, cfg.PlanUsage.StaleAfterMinutes));
            _builder.WorkingAnimation = _animations.Get(cfg.Display);
            _builder.WorkingDots = cfg.Display.WorkingAnimation == WorkingAnimations.Dots;

            if (TickIntro(now, cfg))
            {
                ApplyBrightness(now, cfg);
                return;
            }

            var views = BuildViews(now, cfg);
            var changed = false;
            for (var k = 0; k < KeyCount; k++)
            {
                if (views[k] == _lastViews[k]) continue;
                var img = _renderer.Render(views[k]);
                bool keyChanged;
                lock (_gate)
                {
                    _lastViews[k] = views[k];
                    keyChanged = img.Hash != _images[k].Hash;
                    if (keyChanged) _images[k] = img;
                }
                if (!keyChanged) continue;
                changed = true;
                _writer?.Submit(k, img);
            }
            if (changed) Version++;

            ApplyBrightness(now, cfg);
        }
        catch (Exception ex)
        {
            Log.Error("Rendu des touches", ex);
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    internal KeyView[] BuildViews(DateTimeOffset now, DeckConfig cfg)
    {
        var animMs = now.ToUnixTimeMilliseconds();
        var views = new KeyView[KeyCount];
        if (now < _testPatternUntil)
        {
            for (var k = 0; k < KeyCount; k++) views[k] = KeyViewBuilder.TestPattern(k);
            return views;
        }

        var plan = _plan.Snapshot();
        _builder.TrackLimits(plan, now);

        var alloc = _slots.Allocate(_sessions.Snapshot());
        lock (_gate)
        {
            for (var i = 0; i < SessionSlots; i++) _slotSessions[i] = alloc.Slots[i];
        }
        for (var i = 0; i < SessionSlots; i++)
        {
            // Le compteur de sessions masquées s'affiche sur la dernière touche de la ligne.
            var last = i == SessionSlots - 1;
            // Touches déphasées d'un tiers de cycle : plusieurs sessions au travail ne s'animent pas en même temps.
            var cycle = _builder.WorkingCycleMs;
            views[i] = _builder.Session(alloc.Slots[i], now, animMs,
                last ? alloc.HiddenCount : 0, last ? alloc.HiddenWaiting : 0, phaseOffsetMs: i * cycle / SessionSlots);
        }

        views[KeyFiveHour] = _builder.SessionWindow(plan.FiveHour, plan.Credits, now);
        views[KeySevenDay] = _builder.WeekWindow(plan.SevenDay, plan.Credits, now);
        views[KeyBottomRight] = cfg.Display.BottomRightKey == BottomRightKeys.Api && _usage is not null
            ? _builder.Api(_usage.Api, cfg.Api.LowBalanceUsd, now)
            : KeyViewBuilder.Logo(_logos.Get(cfg.Display.LogoImagePath));
        return views;
    }

    private bool AnyUrgent()
    {
        var now = _time.GetUtcNow();
        foreach (var s in _sessions.Snapshot())
        {
            if (s.State is SessionState.Waiting or SessionState.Working or SessionState.Compacting) return true;
            // Un serveur de développement oublié ne doit pas garder l'écran allumé indéfiniment.
            if (s.State == SessionState.BackgroundTask && now - s.StateSince < MaxAwakeForBackgroundTask) return true;
        }
        return false;
    }

    private static readonly TimeSpan MaxAwakeForBackgroundTask = TimeSpan.FromHours(2);

    private bool IsDimmed(DateTimeOffset now)
    {
        var d = _config.Current.Display;
        if (d.DimAfterMinutes <= 0) return false;
        return now - _lastActivity > TimeSpan.FromMinutes(d.DimAfterMinutes) && !AnyUrgent();
    }

    private void ApplyBrightness(DateTimeOffset now, DeckConfig cfg)
    {
        var target = _locked && cfg.Display.OffWhenLocked ? 0
            : IsDimmed(now) ? cfg.Display.DimBrightness
            : cfg.Display.Brightness;
        if (target == _appliedBrightness) return;
        _appliedBrightness = target;
        _writer?.SetBrightness(target);
    }

    private void OnDeviceConnected(IDeckDevice device)
    {
        Log.Info($"Connecté : {device.Description}");
        var writer = new DeviceWriter(device);
        Interlocked.Exchange(ref _writer, writer)?.Dispose();
        _appliedBrightness = -1;
        if (PlayStartupOnce())
        {
            // Écran noir en attendant la première image.
            var blank = KeyImage.Solid(_renderer.Size, 0, 0, 0);
            lock (_gate) Array.Fill(_images, blank);
        }
        lock (_gate)
        {
            for (var k = 0; k < KeyCount; k++) writer.Submit(k, _images[k]);
        }
        if (_platform.IsElgatoSoftwareRunning())
            Log.Warn("Le logiciel Stream Deck d'Elgato est lancé : fermez-le, sinon il écrasera l'affichage.");
        DeviceStatusChanged?.Invoke();
    }

    private void OnDeviceDisconnected()
    {
        Interlocked.Exchange(ref _writer, null)?.Dispose();
        DeviceStatusChanged?.Invoke();
    }

    public void Dispose()
    {
        _tick?.Dispose();
        _sweep?.Dispose();
        _writer?.Dispose();
        _renderer.Dispose();
    }

    /// <summary>
    /// Thread d'écriture USB : ne garde que la dernière image demandée par touche. Si le périphérique est plus lent que
    /// l'animation, les images intermédiaires sont simplement sautées.
    /// </summary>
    private sealed class DeviceWriter : IDisposable
    {
        private readonly IDeckDevice _device;
        private readonly KeyImage?[] _pending = new KeyImage?[KeyCount];
        private readonly ulong[] _sent = new ulong[KeyCount];
        private readonly AutoResetEvent _signal = new(false);
        private readonly Thread _thread;
        private readonly object _gate = new();
        private int _brightness = -1;
        private volatile bool _stop;

        public DeviceWriter(IDeckDevice device)
        {
            _device = device;
            _thread = new Thread(Run) { IsBackground = true, Name = "StreamDeck output" };
            _thread.Start();
        }

        public void Submit(int key, KeyImage image)
        {
            if (key >= _device.KeyCount) return;
            lock (_gate) _pending[key] = image;
            _signal.Set();
        }

        public void SetBrightness(int percent)
        {
            Volatile.Write(ref _brightness, percent);
            _signal.Set();
        }

        private void Run()
        {
            while (!_stop)
            {
                _signal.WaitOne(1000);
                if (_stop) break;
                try
                {
                    var b = Interlocked.Exchange(ref _brightness, -1);
                    if (b >= 0) _device.SetBrightness(b);

                    for (var k = 0; k < KeyCount && !_stop; k++)
                    {
                        KeyImage? img;
                        lock (_gate)
                        {
                            img = _pending[k];
                            _pending[k] = null;
                        }
                        if (img is null || img.Hash == _sent[k]) continue;
                        _device.SetKeyImage(k, img);
                        _sent[k] = img.Hash;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"Écriture vers le Stream Deck : {ex.Message}");
                    Thread.Sleep(500);
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _signal.Set();
            _thread.Join(TimeSpan.FromSeconds(2));
            _signal.Dispose();
        }
    }
}
