using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Core.Services.Mining.Kick;
using System.Windows.Input;
using Core.Services.Mining;
using Core.Services.Mining.Twitch;
using Core.Services.Twitch.Helix;
using Core.Mining.Twitch;
using Core.Mining.Kick;
using Core.Interfaces;
using System.Windows;
using System.Timers;
using Core.Logging;
using Core.Stores;
using Core.Mining;
using Core.Models;
using Core.Enums;
using Core.Helpers;

namespace Core.Managers
{
    /// <summary>
    /// Mining engine for a single account: active drop campaigns, stream mining, progress tracking, and reward claiming.
    /// </summary>
    /// <remarks>One instance exists per configured account, so any number of accounts mine in parallel. It coordinates
    /// the account's hidden WebView host, selects campaigns to mine, raises UI-facing progress events, and shares the
    /// pinned campaign and last-mined streamer stores with the other accounts.</remarks>
    public sealed class DropsInventoryManager : IDisposable
    {
        /// <summary>
        /// Gets the account this engine mines for.
        /// </summary>
        public AccountModel Account { get; }

        /// <summary>
        /// Gets whether ready rewards are auto-claimed for this account (account override, else global setting).
        /// </summary>
        public bool EffectiveAutoClaim => Account.Overrides.AutoClaimRewards ?? UISettingsManager.Instance.AutoClaimRewards;

        /// <summary>
        /// Gets whether Kick level farming is on for this account (account override, else global setting).
        /// </summary>
        public bool EffectiveKickLevelFarming => Account.Overrides.KickLevelFarming ?? UISettingsManager.Instance.KickLevelFarming;

        /// <summary>
        /// Gets whether the Kick daily reward is claimed for this account (account override, else global setting).
        /// </summary>
        public bool EffectiveKickDailyClaim => Account.Overrides.KickDailyClaim ?? UISettingsManager.Instance.KickDailyClaim;

        /// <summary>
        /// Gets whether badge campaigns are mined first for this account (account override, else global setting).
        /// </summary>
        public bool EffectivePrioritizeBadges => Account.Overrides.PrioritizeBadges ?? UISettingsManager.Instance.PrioritizeBadges;

        /// <summary>
        /// Gets whether emote and raffle-entry campaigns are mined for this account (account override, else global setting).
        /// </summary>
        public bool EffectiveMineAnything => Account.Overrides.MineAnything ?? UISettingsManager.Instance.MineAnything;

        /// <summary>
        /// Gets whether near-zero bandwidth (HEAD-only) mining is on for this account (account override, else global setting).
        /// </summary>
        public bool EffectiveHeadOnly => Account.Overrides.HeadOnlyMining ?? UISettingsManager.Instance.HeadOnlyMining;

        /// <summary>Gets the Twitch stream loop mode for this account.</summary>
        public AudioLoopMode EffectiveTwitchLoopMode =>
            EffectiveHeadOnly ? AudioLoopMode.HeadOnly : AudioLoopMode.Off;

        /// <summary>Gets the Kick stream loop mode for this account.</summary>
        public AudioLoopMode EffectiveKickLoopMode =>
            EffectiveHeadOnly ? AudioLoopMode.HeadOnly : AudioLoopMode.Off;

        /// <summary>
        /// Gets the mining priority for this account (account override, else global setting).
        /// </summary>
        public MiningPriorityMode EffectiveMiningPriority => Account.Overrides.MiningPriorityMode ?? UISettingsManager.Instance.MiningPriorityMode;

        /// <summary>
        /// Gets the game slugs in mining priority order (account game filter, else global filter); empty for an exclude list.
        /// </summary>
        public IReadOnlyList<string> EffectiveGamePriority =>
            Account.Overrides.GameWhitelistSlugs is { } slugs
                ? (Account.Overrides.GameFilterBlacklistMode ? [] : slugs)
                : UISettingsManager.Instance.GetGamePriority(Account.Platform);

        /// <summary>
        /// Gets the streamers watched first on this account's platform (account override, else global list).
        /// </summary>
        /// <remarks>
        /// Account overrides saved before logins were validated can still hold entries like "perzzon.", so they are
        /// cleaned here too (the global list is cleaned when settings load).
        /// </remarks>
        public IReadOnlyList<string> EffectivePriorityStreamers =>
            Account.Overrides.PriorityStreamers is { } overrides
                ? overrides
                    .Select(login => StreamerLogin.Clean(login, Account.Platform))
                    .OfType<string>()
                    .Distinct()
                    .ToList()
                : UISettingsManager.Instance.GetPriorityStreamers(Account.Platform);

        /// <summary>
        /// Applies this account's game filter, or the global filter when the account has no override.
        /// </summary>
        private bool IsCampaignAllowed(DropsCampaign campaign) =>
            // Open reward campaigns are not games: a game filter says nothing about them (they have their own setting).
            campaign.IsRewardCampaign ||
            (EffectiveMineAnything || !campaign.HasEmote) &&
            (Account.Overrides.GameWhitelistSlugs is { } slugs
                ? UISettingsManager.IsAllowedByGameFilter(campaign, slugs, Account.Overrides.GameFilterBlacklistMode)
                : UISettingsManager.Instance.IsCampaignAllowedByWhitelist(campaign));

        /// <summary>
        /// Lists the games (slug and display name) seen in this account's most recent campaign load, before any game filter.
        /// </summary>
        public IReadOnlyList<(string Slug, string Name)> GetKnownGames()
        {
            lock (_campaignSnapshotSync)
            {
                List<(string Slug, string Name)> live = [.. _lastKnownCampaigns
                    .Where(c => !c.IsRewardCampaign && !string.IsNullOrWhiteSpace(c.Slug))
                    .Select(c => (Slug: c.Slug.Trim().ToLowerInvariant(), Name: c.GameName))];

                List<(string Slug, string Name)> all = [.. live.Concat(_extraKnownGames.Select(g => (g.Slug, g.Name)))];

                // A game can be known under two slugs (Twitch's own and one generated from its name); list it once.
                Dictionary<string, string> aliases = GameSlugAliases.BuildAliasMap(all, live.Select(x => x.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase));

                return all
                    .Where(x => !aliases.ContainsKey(x.Slug))
                    .GroupBy(x => x.Slug, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        /// <summary>
        /// Re-applies this account's overrides after they were edited: refilters campaigns and re-evaluates mining.
        /// </summary>
        public void NotifyAccountSettingsChanged() => _ = ApplyAccountSettingsChangeAsync();

        private async Task ApplyAccountSettingsChangeAsync()
        {
            try
            {
                RefreshActiveCampaignsFromLatestSnapshot();

                // Unlike a campaign-list change, this must re-evaluate even with zero campaigns:
                // turning level farming off has to stop the farmed stream.
                if (_isPaused || (TwitchWebView == null && KickWebView == null))
                    return;

                await StartMiningStreams(true);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Miner", "Failed to apply account settings change.", ex);
            }
        }

        /// <summary>
        /// Navigates a host away from its stream page so playback and watch-time stop.
        /// </summary>
        private static async Task StopStreamAsync(IWebViewHost host)
        {
            try
            {
                await await Application.Current.Dispatcher.InvokeAsync(() => host.NavigateToBlankAsync());
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Miner", $"Failed to stop stream playback: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether this engine drives the shared Twitch EventSub watcher.
        /// Only one Twitch account should do so, since the Helix service holds a single mined-channel watch.
        /// </summary>
        public bool UseHelixWatcher { get; set; }

        /// <summary>
        /// Gets the collection of currently active drop campaigns displayed in the inventory UI, including Twitch open
        /// reward campaigns (<see cref="DropsCampaign.IsRewardCampaign"/>), which the inventory shows in their own list.
        /// </summary>
        public ObservableCollection<DropsCampaign> ActiveCampaigns { get; } = new ObservableCollection<DropsCampaign>();

        /// <summary>
        /// Gets the WebView host used for Twitch drops operations, or null if not yet initialized or the account is not logged in.
        /// </summary>
        public IWebViewHost? TwitchWebView => _isAuthenticated ? _twitchHost : null;

        /// <summary>
        /// Gets the WebView host used for Kick drops operations, or null if not yet initialized or the account is not logged in.
        /// </summary>
        public IWebViewHost? KickWebView => _isAuthenticated ? _kickHost : null;

        private IWebViewHost? _twitchHost;
        private IWebViewHost? _kickHost;
        private volatile bool _isAuthenticated;

        /// <summary>
        /// Occurs when live Twitch campaign or drop progress percentages change.
        /// </summary>
        /// <remarks>The first value is overall campaign completion (0–100). The second value is progress toward the current unclaimed reward (0–100).</remarks>
        public event Action<byte, byte>? TwitchProgressChanged;

        /// <summary>
        /// Occurs when live Kick campaign or drop progress percentages change.
        /// </summary>
        /// <remarks>The first value is overall campaign completion (0–100). The second value is progress toward the current unclaimed reward (0–100).</remarks>
        public event Action<byte, byte>? KickProgressChanged;

        /// <summary>
        /// Occurs when the time left on the mined Twitch campaign or its next reward changes.
        /// </summary>
        /// <remarks>The first value is seconds until the campaign completes; the second is seconds until the next reward. Zero means unknown or finished.</remarks>
        public event Action<int, int>? TwitchTimeRemainingChanged;

        /// <summary>
        /// Occurs when the time left on the mined Kick campaign or its next reward changes.
        /// </summary>
        /// <remarks>The first value is seconds until the campaign completes; the second is seconds until the next reward. Zero means unknown or finished.</remarks>
        public event Action<int, int>? KickTimeRemainingChanged;

        /// <summary>
        /// Gets whether Kick general-drop streamer discovery has finished at least once for this engine.
        /// </summary>
        public bool KickGeneralDropDiscoveryCompleted { get; private set; }

        /// <summary>
        /// Occurs when Kick general-drop streamer discovery finishes, whether or not it found any streamers.
        /// </summary>
        public event Action? KickGeneralDropDiscoveryCompletedEvent;

        /// <summary>
        /// Gets whether Twitch general-drop streamer discovery has finished at least once for this engine.
        /// </summary>
        public bool TwitchGeneralDropDiscoveryCompleted { get; private set; }

        /// <summary>
        /// Occurs when Twitch general-drop streamer discovery finishes, whether or not it found any streamers.
        /// </summary>
        public event Action? TwitchGeneralDropDiscoveryCompletedEvent;

        private void RaiseProgress(Platform platform, DropsCampaign? campaign, byte campaignPct, byte dropPct)
        {
            PlatformProgressState state = platform == Platform.Twitch ? _twitchProgress : _kickProgress;
            (int campaignSeconds, int dropSeconds) = MiningProgressCalculator.CalculateRemainingSeconds(campaign, state);

            if (platform == Platform.Twitch)
            {
                TwitchProgressChanged?.Invoke(campaignPct, dropPct);
                TwitchTimeRemainingChanged?.Invoke(campaignSeconds, dropSeconds);
            }
            else
            {
                KickProgressChanged?.Invoke(campaignPct, dropPct);
                KickTimeRemainingChanged?.Invoke(campaignSeconds, dropSeconds);
            }
        }

        /// <summary>
        /// Raised when the Kick viewer level progress is refreshed.
        /// </summary>
        public event Action<KickLevelProgress>? KickLevelChanged;

        /// <summary>
        /// Raised with the Kick daily streak (days, when known) and the daily challenge (when one is active) after each check.
        /// </summary>
        public event Action<int?, KickChallenge?>? KickDailyChanged;

        /// <summary>
        /// Occurs when the miner status label changes (for example, Idle, Starting, Evaluating, or Mining).
        /// </summary>
        public event Action<string>? MinerStatusChanged;

        /// <summary>
        /// Occurs when the Twitch channel being mined changes.
        /// </summary>
        /// <remarks>An empty string indicates that no Twitch channel is currently being mined.</remarks>
        public event Action<string>? TwitchChannelChanged;

        /// <summary>
        /// Occurs when the Kick channel being mined changes.
        /// </summary>
        /// <remarks>An empty string indicates that no Kick channel is currently being mined.</remarks>
        public event Action<string>? KickChannelChanged;

        /// <summary>
        /// Occurs when Kick channel metadata (live state, profile images) is refreshed for eligible streamers.
        /// </summary>
        public event Action<IReadOnlyDictionary<string, LiveChannelSnapshot>>? KickStreamerMetadataChanged;

        /// <summary>
        /// Occurs when Twitch channel metadata (live state, profile images) is refreshed for eligible streamers.
        /// </summary>
        /// <remarks>
        /// Snapshots are keyed by login slug. Also raised when EventSub updates the mined channel cache.
        /// </remarks>
        public event Action<IReadOnlyDictionary<string, LiveChannelSnapshot>>? TwitchStreamerMetadataChanged;

        /// <summary>
        /// Occurs when the Twitch campaign being mined changes.
        /// </summary>
        /// <remarks>Arguments are the campaign display name, game image URL and game name. An empty name with a null URL means the selection was cleared.</remarks>
        public event Action<string, string?, string?>? TwitchCampaignChanged;

        /// <summary>
        /// Occurs when the Kick campaign being mined changes.
        /// </summary>
        /// <remarks>Arguments are the campaign display name, game image URL and game name. An empty name with a null URL means the selection was cleared.</remarks>
        public event Action<string, string?, string?>? KickCampaignChanged;

        /// <summary>
        /// Occurs when the current Twitch reward being progressed changes.
        /// </summary>
        /// <remarks>Arguments are the reward display name and image URL. An empty name with a null URL means the selection was cleared.</remarks>
        public event Action<string, string?>? TwitchDropChanged;

        /// <summary>
        /// Occurs when the current Kick reward being progressed changes.
        /// </summary>
        /// <remarks>Arguments are the reward display name and image URL. An empty name with a null URL means the selection was cleared.</remarks>
        public event Action<string, string?>? KickDropChanged;

        private string? _currentTwitchLogin; // login of the Twitch streamer currently being mined
        private string? _currentKickLogin;   // login of the Kick streamer currently being mined
        private IGqlService? _twitchGqlService;

        private readonly ActiveCampaignSelectionContext _selection = new();
        private readonly ActiveCampaignUpdater _campaignUpdater = new();
        private readonly PlatformProgressState _twitchProgress = new();
        private readonly PlatformProgressState _kickProgress = new();
        private readonly PinnedCampaignStore _pinnedCampaignStore = PinnedCampaignStore.Shared;
        private readonly LastMinedStreamersStore _lastMinedStreamers = LastMinedStreamersStore.Shared;
        private readonly ITwitchHelixService _twitchHelixService = TwitchHelixService.Instance;
        private readonly GeneralDropDiscoveryCache _twitchGeneralDropCache = new();
        private readonly GeneralDropDiscoveryCache _kickGeneralDropCache = new();
        private ITwitchLiveChannelApi _twitchLiveChannelApi = null!;
        private IKickLiveChannelApi _kickLiveChannelApi = null!;
        private readonly MiningOrchestrator _miningOrchestrator = new();
        private readonly StreamHealthMonitor _streamHealthMonitor = new();
        private readonly WebViewUiRunner _webViewUiRunner = new();
        private KickStreamerSelector? _kickStreamerSelector;
        private TwitchStreamerSelector? _twitchStreamerSelector;
        private TwitchStreamPageReader? _twitchPageReader;
        private KickStreamPageReader? _kickPageReader;

        private bool _lastKnownKickOnlineState;
        private bool _lastKnownTwitchOnlineState;

        // Timer for live ticking
        private readonly System.Timers.Timer _liveProgressTimer = new(1000);

        private readonly System.Timers.Timer _progressVerifyTimer = new(TimeSpan.FromMinutes(2).TotalMilliseconds);
        private readonly System.Timers.Timer _kickLevelTimer = new(TimeSpan.FromSeconds(30).TotalMilliseconds);
        private int _kickLevelRefreshing;
        private int _kickDailyChecking;
        private DateTime _lastKickDailyCheck = DateTime.MinValue;
        private readonly Dictionary<string, int> _kickClaimAttempts = new();
        // About once a minute. Slightly under 60s because the 30s timer ticks jitter, and an exact minute would often wait for the tick after.
        private static readonly TimeSpan KickDailyCheckInterval = TimeSpan.FromSeconds(55);
        private const int KickDailyMaxClaimAttempts = 3;
        private System.Timers.Timer? _recheckTimer;
        private System.Timers.Timer? _rewardWindowTimer;
        private readonly SemaphoreSlim _progressVerifyLock = new(1, 1);
        private int _progressVerifyScheduled;

        // Twitch campaigns whose locally counted minutes Twitch never credited, deprioritised until the given time.
        private readonly Dictionary<string, (DateTime Until, int Strikes)> _twitchUntracked = new(StringComparer.Ordinal);
        private string? _twitchAbsentCampaignId;
        private int _twitchAbsentVerifies;

        // Consecutive successful inventory checks (one every 2 minutes) that may find no record of the mined campaign
        // before it counts as untracked. Twitch normally lists a campaign within a minute or two of watching.
        private const int TwitchAbsentVerifyLimit = 8;

        private readonly SemaphoreSlim _startMiningLock = new(1, 1);
        private CancellationTokenSource? _startMiningCts;
        private bool _isPaused;
        private readonly object _campaignSnapshotSync = new();
        private List<DropsCampaign> _lastKnownCampaigns = new();
        private List<(Platform Platform, string Slug, string Name)> _extraKnownGames = [];

        private readonly SemaphoreSlim _kickMetadataLock = new(1, 1);
        private readonly System.Timers.Timer _kickMetadataTimer = new(TimeSpan.FromSeconds(45).TotalMilliseconds);
        private int _kickMetadataRefreshScheduled;
        private int _kickMetadataRerunRequested;
        private IReadOnlyDictionary<string, LiveChannelSnapshot> _kickStreamerMetadata =
            new Dictionary<string, LiveChannelSnapshot>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the most recently fetched Kick streamer metadata keyed by channel login.
        /// </summary>
        public IReadOnlyDictionary<string, LiveChannelSnapshot> KickStreamerMetadata => _kickStreamerMetadata;

        private readonly SemaphoreSlim _twitchMetadataLock = new(1, 1);
        private readonly System.Timers.Timer _twitchMetadataTimer = new(TimeSpan.FromSeconds(45).TotalMilliseconds);
        private int _twitchMetadataRefreshScheduled;
        private int _twitchMetadataRerunRequested;
        private IReadOnlyDictionary<string, LiveChannelSnapshot> _twitchStreamerMetadata =
            new Dictionary<string, LiveChannelSnapshot>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the most recently fetched Twitch streamer metadata keyed by channel login.
        /// </summary>
        public IReadOnlyDictionary<string, LiveChannelSnapshot> TwitchStreamerMetadata => _twitchStreamerMetadata;

        private static bool IsVerboseDebugEnabled => UISettingsManager.Instance.VerboseDebugLogging;

        /// <summary>
        /// Logs a message at the informational level if verbose debug logging is enabled.
        /// </summary>
        /// <param name="scope">The logical scope or category associated with the log message. Used to group related log entries.</param>
        /// <param name="message">The message to log. Should provide relevant information about the operation or event.</param>
        private static void VerboseLog(string scope, string message) =>
            AppLogger.Debug(scope, message);

        /// <summary>
        /// Gets a command that switches the currently mined campaign to the specified campaign when the miner is not paused.
        /// </summary>
        /// <remarks>When executed, this command updates the pinned campaign ID and restarts stream mining.
        /// It has no effect if the miner is paused or the campaign argument is null.</remarks>
        public ICommand SwitchCampaignCommand => new Utility.RelayCommand<DropsCampaign>(async campaign =>
        {
            if (campaign == null || _isPaused)
                return;

            // A deprioritised campaign is left out of the candidates, which would silently ignore the user's choice.
            // Give it a fresh start instead; it is deprioritised again if Twitch still does not credit it.
            ClearTwitchCampaignUntracked(campaign.Id);

            AppLogger.Info("Miner", $"User manually switched to campaign '{campaign.Name}' ({campaign.Id}).");
            _pinnedCampaignStore.SetCampaignId(campaign.Id);
            await StartMiningStreams(true);
        });


        /// <summary>
        /// Initializes a new mining engine for the given account.
        /// </summary>
        /// <param name="account">The account this engine mines for.</param>
        public DropsInventoryManager(AccountModel account)
        {
            Account = account;

            UISettingsManager.Instance.MiningPriorityModeChanged += OnMiningPriorityModeChanged;
            UISettingsManager.Instance.GameWhitelistChanged += OnGameWhitelistChanged;
            UISettingsManager.Instance.KickLevelFarmingChanged += OnKickLevelFarmingChanged;
            UISettingsManager.Instance.PrioritizeBadgesChanged += OnPrioritizeBadgesChanged;
            UISettingsManager.Instance.MineAnythingChanged += OnMineAnythingChanged;
            UISettingsManager.Instance.MineRewardCampaignsChanged += OnMineRewardCampaignsChanged;
            UISettingsManager.Instance.HeadOnlyMiningChanged += OnHeadOnlyMiningChanged;
            _twitchHelixService.Authenticated += OnTwitchHelixAuthenticated;
            ConnectivityMonitor.Instance.ConnectionLost += OnConnectionLost;
            ConnectivityMonitor.Instance.ConnectionRestored += OnConnectionRestored;

            _liveProgressTimer.Elapsed += OnLiveProgressTick;
            _liveProgressTimer.AutoReset = true;

            _progressVerifyTimer.Elapsed += (_, _) => ScheduleServerProgressVerification();
            _progressVerifyTimer.AutoReset = true;

            _kickLevelTimer.Elapsed += (_, _) =>
            {
                ScheduleKickLevelRefresh();
                ScheduleKickDailyCheck();
            };
            _kickLevelTimer.AutoReset = true;

            _kickMetadataTimer.Elapsed += (_, _) => ScheduleKickStreamerMetadataRefresh();
            _kickMetadataTimer.AutoReset = true;
            _kickMetadataTimer.Start();

            _twitchMetadataTimer.Elapsed += (_, _) => ScheduleTwitchStreamerMetadataRefresh();
            _twitchMetadataTimer.AutoReset = true;
            _twitchMetadataTimer.Start();

            _twitchHelixService.SnapshotsChanged += OnTwitchHelixSnapshotsChanged;

            RefreshMiningServices();
        }

        /// <summary>
        /// Handles changes to the mining priority mode by applying the specified mode.
        /// </summary>
        /// <param name="mode">The new mining priority mode to apply.</param>
        private void OnMiningPriorityModeChanged(MiningPriorityMode mode)
        {
            if (Account.Overrides.MiningPriorityMode.HasValue)
                return;

            _ = ApplyMiningPriorityModeChangeAsync(mode);
        }
        /// <summary>
        /// Re-evaluates mining when the Kick level farming toggle changes.
        /// </summary>
        private void OnKickLevelFarmingChanged(bool enabled)
        {
            if (Account.Overrides.KickLevelFarming.HasValue)
                return;

            AppLogger.Info("Miner", $"Kick level farming {(enabled ? "enabled" : "disabled")}. Triggering re-evaluation.");

            if (_isPaused || KickWebView == null)
                return;

            _ = StartMiningStreams(true);
        }
        /// <summary>
        /// Re-evaluates mining when the badge prioritization toggle changes.
        /// </summary>
        private void OnPrioritizeBadgesChanged(bool enabled)
        {
            if (Account.Overrides.PrioritizeBadges.HasValue)
                return;

            AppLogger.Info("Miner", $"Badge prioritization {(enabled ? "enabled" : "disabled")}. Triggering re-evaluation.");

            if (_isPaused || (TwitchWebView == null && KickWebView == null) || !ActiveCampaigns.Any())
                return;

            _ = StartMiningStreams(true);
        }
        /// <summary>
        /// Re-filters the campaign list and re-evaluates mining when the "mine anything" toggle changes.
        /// </summary>
        private void OnMineAnythingChanged(bool enabled)
        {
            if (Account.Overrides.MineAnything.HasValue)
                return;

            _ = ApplyMineAnythingChangeAsync(enabled);
        }
        /// <summary>
        /// Refreshes the active campaigns after the "mine anything" setting changes and restarts stream selection.
        /// </summary>
        private async Task ApplyMineAnythingChangeAsync(bool enabled)
        {
            try
            {
                AppLogger.Info("Miner", $"Mine anything {(enabled ? "enabled" : "disabled")}. Triggering re-evaluation.");

                RefreshActiveCampaignsFromLatestSnapshot();

                if (_isPaused || (TwitchWebView == null && KickWebView == null))
                    return;

                await StartMiningStreams(true);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Miner", "Failed to apply mine anything change immediately.", ex);
            }
        }
        /// <summary>
        /// Re-evaluates mining when the "mine open reward campaigns" toggle changes.
        /// </summary>
        private void OnMineRewardCampaignsChanged(bool enabled)
        {
            AppLogger.Info("Miner", $"Mining open reward campaigns {(enabled ? "enabled" : "disabled")}. Triggering re-evaluation.");

            if (_isPaused || (TwitchWebView == null && KickWebView == null))
                return;

            _ = StartMiningStreams(true);
        }
        /// <summary>
        /// Re-evaluates mining when the near-zero bandwidth (HEAD-only) toggle changes.
        /// </summary>
        private void OnHeadOnlyMiningChanged(bool enabled)
        {
            if (Account.Overrides.HeadOnlyMining.HasValue)
                return;

            AppLogger.Info("Miner", $"Near-zero bandwidth (HEAD-only) mining {(enabled ? "enabled" : "disabled")}. Triggering re-evaluation.");

            if (_isPaused || (TwitchWebView == null && KickWebView == null)
                || (_selection.CurrentTwitchCampaign == null && _selection.CurrentKickCampaign == null))
                return;

            _ = StartMiningStreams(true);
        }
        /// <summary>
        /// Handles changes to the game whitelist for the specified platform.
        /// </summary>
        /// <param name="platform">The platform for which the game whitelist has changed.</param>
        private void OnGameWhitelistChanged(Platform platform)
        {
            if (platform != Account.Platform || Account.Overrides.GameWhitelistSlugs != null)
                return;

            _ = ApplyGameWhitelistChangeAsync(platform);
        }
        /// <summary>
        /// Starts a stream evaluation when Helix becomes ready after Twitch mining already ran without it.
        /// </summary>
        /// <remarks>Without Helix every Twitch channel lookup fails, so an evaluation that ran earlier found no stream;
        /// nothing else would retry it until the next scheduled re-evaluation, up to an hour later.</remarks>
        private void OnTwitchHelixAuthenticated()
        {
            if (Account.Platform != Platform.Twitch || _isPaused || TwitchWebView == null)
                return;

            // The chip refresh is a no-op without Helix, so any request made before it was ready was lost.
            ScheduleTwitchStreamerMetadataRefresh();

            _ = Task.Run(async () =>
            {
                try
                {
                    bool needsStream = await Application.Current.Dispatcher.InvokeAsync(() =>
                        _selection.CurrentTwitchCampaign == null
                        && ActiveCampaigns.Any(c => c.Platform == Platform.Twitch && c.HasProgressToMake(EffectiveAutoClaim)));

                    if (!needsStream)
                        return;

                    AppLogger.Info("Miner", "Twitch Helix became ready with no Twitch stream selected. Triggering re-evaluation.");
                    await StartMiningStreams(true);
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Miner", "Failed to re-evaluate after Helix authentication.", ex);
                }
            });
        }

        /// <summary>
        /// Applies a change to the mining priority mode and triggers an immediate re-evaluation of active campaigns if
        /// applicable.
        /// </summary>
        /// <remarks>If the miner is paused, there are no active campaigns, or no webviews are
        /// initialized, the re-evaluation is skipped. Logging is performed to indicate the outcome of the
        /// operation.</remarks>
        /// <param name="mode">The new mining priority mode to apply. Determines how mining resources are prioritized during stream
        /// evaluation.</param>
        /// <returns>A task that represents the asynchronous operation.</returns>
        private async Task ApplyMiningPriorityModeChangeAsync(MiningPriorityMode mode)
        {
            try
            {
                AppLogger.Info("Miner", $"Mining priority mode changed to {mode}. Triggering immediate re-evaluation.");

                if (_isPaused)
                {
                    AppLogger.Warn("Miner", "Priority mode changed while miner is paused; re-evaluation skipped.");
                    return;
                }

                if (!ActiveCampaigns.Any())
                {
                    AppLogger.Warn("Miner", "Priority mode changed but there are no active campaigns; re-evaluation skipped.");
                    return;
                }

                if (TwitchWebView == null && KickWebView == null)
                {
                    AppLogger.Warn("Miner", "Priority mode changed but no webviews are initialized; re-evaluation skipped.");
                    return;
                }

                AppLogger.Debug("Miner", $"Immediate re-evaluation starting after priority mode change. activeCampaigns={ActiveCampaigns.Count}");
                await StartMiningStreams(true);
                AppLogger.Debug("Miner", "Immediate re-evaluation completed after priority mode change.");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Miner", "Failed to apply mining priority mode change immediately.", ex);
            }
        }
        /// <summary>
        /// Applies changes to the game whitelist for the specified platform and triggers an immediate re-evaluation of
        /// active campaigns if appropriate.
        /// </summary>
        /// <remarks>Re-evaluation is skipped if the miner is paused, if there are no active campaigns
        /// after filtering, or if no webviews are initialized. Logging is performed to provide information about the
        /// operation's progress and any conditions that prevent re-evaluation.</remarks>
        /// <param name="platform">The platform for which the game whitelist has changed. Determines which set of campaigns and streams are
        /// affected by the update.</param>
        /// <returns>A task that represents the asynchronous operation of applying the whitelist change and re-evaluating active
        /// campaigns.</returns>
        private async Task ApplyGameWhitelistChangeAsync(Platform platform)
        {
            try
            {
                AppLogger.Info("Miner", $"{platform} game whitelist changed. Triggering immediate re-evaluation.");

                RefreshActiveCampaignsFromLatestSnapshot();

                if (_isPaused)
                {
                    AppLogger.Warn("Miner", "Whitelist changed while miner is paused; re-evaluation skipped.");
                    return;
                }

                // Re-evaluate even with zero campaigns left: a whitelist that excludes everything currently being mined
                // must stop that stream (the orchestrator turns an empty list into Idle).
                if (TwitchWebView == null && KickWebView == null)
                {
                    AppLogger.Warn("Miner", "Whitelist changed but no webviews are initialized; re-evaluation skipped.");
                    return;
                }

                AppLogger.Debug("Miner", $"Immediate re-evaluation starting after whitelist change. activeCampaigns={ActiveCampaigns.Count}");
                await StartMiningStreams(true);
                AppLogger.Debug("Miner", "Immediate re-evaluation completed after whitelist change.");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Miner", "Failed to apply game whitelist change immediately.", ex);
            }
        }
        /// <summary>
        /// Refreshes the list of active campaigns using the most recent campaign snapshot and updates the UI
        /// accordingly.
        /// </summary>
        /// <remarks>This method synchronizes the active campaigns with the latest known snapshot and
        /// applies UI filters to determine which campaigns are displayed. It must be called on the UI thread, as it
        /// updates UI-bound collections and settings.</remarks>
        private void RefreshActiveCampaignsFromLatestSnapshot()
        {
            List<DropsCampaign> snapshot;
            lock (_campaignSnapshotSync)
            {
                snapshot = [.. _lastKnownCampaigns];
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                List<DropsCampaign> sourceCampaigns = snapshot.Count != 0
                    ? snapshot
                    : [.. ActiveCampaigns];

                UISettingsManager.Instance.UpdateAvailableGameFilterOptions([.. sourceCampaigns.Where(c => !c.IsRewardCampaign)], _extraKnownGames);

                // Materialize before iterating to avoid concurrent modification
                List<DropsCampaign> filteredCampaigns = ActiveCampaignFilter.FilterForDisplay(sourceCampaigns, IsCampaignAllowed);

                ActiveCampaigns.Clear();
                foreach (DropsCampaign campaign in filteredCampaigns)
                    ActiveCampaigns.Add(campaign);

                _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
            });
        }
        /// <summary>
        /// Handles the timer tick event to update live progress for active Twitch and Kick campaigns.
        /// </summary>
        private void OnLiveProgressTick(object? sender, ElapsedEventArgs e)
        {
            bool twitchWasSelected = _selection.CurrentTwitchCampaign != null;
            bool kickWasSelected = _selection.CurrentKickCampaign != null;

            if (_selection.CurrentTwitchCampaign != null)
            {
                LiveProgressTracker.ProcessTick(
                    "Twitch",
                    Platform.Twitch,
                    _selection.CurrentTwitchCampaign,
                    _twitchProgress,
                    reward => TwitchDropChanged?.Invoke(reward?.Name ?? string.Empty, reward?.ImageUrl),
                    (platform, campaignId, minutes) => _campaignUpdater.ApplyMinuteProgress(ActiveCampaigns, _selection, platform, campaignId, minutes, VerboseLog, EffectiveAutoClaim),
                    (campPct, dropPct) => RaiseProgress(Platform.Twitch, _selection.CurrentTwitchCampaign, campPct, dropPct),
                    VerboseLog);
            }

            if (_selection.CurrentKickCampaign != null)
            {
                LiveProgressTracker.ProcessTick(
                    "Kick",
                    Platform.Kick,
                    _selection.CurrentKickCampaign,
                    _kickProgress,
                    reward => KickDropChanged?.Invoke(reward?.Name ?? string.Empty, reward?.ImageUrl),
                    (platform, campaignId, minutes) => _campaignUpdater.ApplyMinuteProgress(ActiveCampaigns, _selection, platform, campaignId, minutes, VerboseLog, EffectiveAutoClaim),
                    (campPct, dropPct) => RaiseProgress(Platform.Kick, _selection.CurrentKickCampaign, campPct, dropPct),
                    VerboseLog);
            }

            // A tick that found nothing left to mine clears the selection; without a re-evaluation the stream keeps
            // playing and the status stays "Mining".
            if (twitchWasSelected && _selection.CurrentTwitchCampaign == null ||
                kickWasSelected && _selection.CurrentKickCampaign == null)
            {
                _ = StartMiningStreams(true);
            }
        }
        /// <summary>
        /// Initializes the Twitch and Kick web views using the specified hosts.
        /// </summary>
        /// <param name="twitch">The host instance to associate with the Twitch web view. Cannot be null.</param>
        /// <param name="kick">The host instance to associate with the Kick web view. Cannot be null.</param>
        /// <exception cref="ArgumentNullException">Thrown if <paramref name="twitch"/> or <paramref name="kick"/> is null.</exception>
        public void InitializeWebViews(IWebViewHost? twitch, IWebViewHost? kick)
        {
            _twitchHost = twitch;
            _kickHost = kick;
            RefreshMiningServices();
            ScheduleKickStreamerMetadataRefresh();
            ScheduleTwitchStreamerMetadataRefresh();
        }

        /// <summary>
        /// Sets whether the account is logged in. While it is not, the web views are withheld from every mining and
        /// metadata path, and losing the login stops any mining that was running.
        /// </summary>
        public void SetAuthenticated(bool authenticated)
        {
            if (_isAuthenticated == authenticated)
                return;

            _isAuthenticated = authenticated;
            RefreshMiningServices();

            if (authenticated)
            {
                ScheduleKickStreamerMetadataRefresh();
                ScheduleTwitchStreamerMetadataRefresh();
                return;
            }

            _ = PauseMiningAsync();
        }

        /// <summary>
        /// Debounces a background refresh of Kick streamer live state and profile images for inventory UI chips.
        /// </summary>
        public void ScheduleKickStreamerMetadataRefresh()
        {
            if (KickWebView == null)
                return;

            if (Interlocked.CompareExchange(ref _kickMetadataRefreshScheduled, 1, 0) != 0)
            {
                // A refresh is already running with the logins it saw at its start (for example before general-drop
                // discovery finished), so run once more when it completes instead of dropping this request.
                Interlocked.Exchange(ref _kickMetadataRerunRequested, 1);
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(400);
                    await RefreshKickStreamerMetadataAsync();
                }
                catch (OperationCanceledException)
                {
                    // Expected when superseded.
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("KickMetadata", $"Streamer metadata refresh failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _kickMetadataRefreshScheduled, 0);

                    if (Interlocked.Exchange(ref _kickMetadataRerunRequested, 0) == 1)
                        ScheduleKickStreamerMetadataRefresh();
                }
            });
        }

        /// <summary>
        /// Fetches Kick channel snapshots for all eligible streamers across active Kick campaigns.
        /// </summary>
        public async Task RefreshKickStreamerMetadataAsync(CancellationToken ct = default)
        {
            if (KickWebView == null)
                return;

            List<DropsCampaign> kickCampaigns = await Application.Current.Dispatcher.InvokeAsync(() =>
                ActiveCampaigns.Where(c => c.Platform == Platform.Kick).ToList());

            // Campaigns with short streamer lists (typically general drops) go first so their chips fill in quickly.
            const int priorityLoginLimit = 20;
            HashSet<string> logins = new(StringComparer.OrdinalIgnoreCase);
            List<string> priorityLogins = [];
            List<string> otherLogins = [];
            List<(DropsCampaign Campaign, IReadOnlyList<string> Logins)> campaignLogins = [];
            foreach (DropsCampaign campaign in kickCampaigns)
            {
                campaignLogins.Add((campaign, await _kickLiveChannelApi
                    .GetEligibleLoginsAsync(campaign, allowDirectoryDiscovery: false, ct)
                    .ConfigureAwait(false)));
            }

            foreach ((DropsCampaign _, IReadOnlyList<string> list) in campaignLogins.OrderBy(x => x.Logins.Count))
            {
                foreach (string login in list)
                {
                    if (logins.Add(login))
                        (list.Count <= priorityLoginLimit ? priorityLogins : otherLogins).Add(login);
                }
            }

            if (logins.Count == 0)
            {
                _kickStreamerMetadata = new Dictionary<string, LiveChannelSnapshot>(StringComparer.OrdinalIgnoreCase);
                Application.Current.Dispatcher.Invoke(() =>
                    KickStreamerMetadataChanged?.Invoke(_kickStreamerMetadata));
                return;
            }

            await _kickMetadataLock.WaitAsync(ct);
            try
            {
                ConcurrentDictionary<string, LiveChannelSnapshot> snapshots = new(StringComparer.OrdinalIgnoreCase);
                ParallelOptions options = new() { MaxDegreeOfParallelism = 6, CancellationToken = ct };

                void Publish()
                {
                    Dictionary<string, LiveChannelSnapshot> published = new(snapshots, StringComparer.OrdinalIgnoreCase);
                    _kickStreamerMetadata = published;
                    Application.Current.Dispatcher.Invoke(() =>
                        KickStreamerMetadataChanged?.Invoke(published));
                }

                async ValueTask Fetch(string login, CancellationToken token)
                {
                    LiveChannelSnapshot? snapshot = await _kickLiveChannelApi.GetChannelAsync(login, token);
                    if (snapshot != null)
                        snapshots[login] = snapshot;
                }

                await Parallel.ForEachAsync(priorityLogins, options, Fetch);

                // Show the short lists straight away; the long ones follow.
                if (otherLogins.Count > 0)
                    Publish();

                await Parallel.ForEachAsync(otherLogins, options, Fetch);

                Publish();

                AppLogger.Debug(
                    "KickMetadata",
                    $"Refreshed {snapshots.Count}/{logins.Count} Kick streamer snapshots ({snapshots.Values.Count(s => s.IsLive)} live).");
            }
            finally
            {
                _kickMetadataLock.Release();
            }
        }

        /// <summary>
        /// Debounces a background refresh of Twitch streamer live state and profile images for inventory UI chips.
        /// </summary>
        /// <remarks>No-op when Helix is not authenticated. Uses Helix REST only (no EventSub subscriptions).</remarks>
        public void ScheduleTwitchStreamerMetadataRefresh()
        {
            if (!_twitchHelixService.IsAuthenticated)
                return;

            if (Interlocked.CompareExchange(ref _twitchMetadataRefreshScheduled, 1, 0) != 0)
            {
                // A refresh is already running with the logins it saw at its start (for example before general-drop
                // discovery finished), so run once more when it completes instead of dropping this request.
                Interlocked.Exchange(ref _twitchMetadataRerunRequested, 1);
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(400);
                    await RefreshTwitchStreamerMetadataAsync();
                }
                catch (OperationCanceledException)
                {
                    // Expected when superseded.
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TwitchMetadata", $"Streamer metadata refresh failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _twitchMetadataRefreshScheduled, 0);

                    if (Interlocked.Exchange(ref _twitchMetadataRerunRequested, 0) == 1)
                        ScheduleTwitchStreamerMetadataRefresh();
                }
            });
        }

        /// <summary>
        /// Fetches Twitch channel snapshots for all eligible streamers across active Twitch campaigns.
        /// </summary>
        /// <remarks>
        /// Raises <see cref="TwitchStreamerMetadataChanged"/> on the UI thread when complete.
        /// EventSub is not used for this pass; see <see cref="ITwitchHelixService.SetMinedChannelWatcherAsync"/>.
        /// </remarks>
        /// <param name="ct">Cancellation token.</param>
        /// <returns>A task that represents the asynchronous metadata refresh.</returns>
        public async Task RefreshTwitchStreamerMetadataAsync(CancellationToken ct = default)
        {
            if (!_twitchHelixService.IsAuthenticated)
                return;

            List<DropsCampaign> twitchCampaigns = await Application.Current.Dispatcher.InvokeAsync(() =>
                ActiveCampaigns.Where(c => c.Platform == Platform.Twitch).ToList());

            // Campaigns with short streamer lists (typically general drops) go first so their chips fill in quickly.
            const int priorityLoginLimit = 20;
            HashSet<string> logins = new(StringComparer.OrdinalIgnoreCase);
            List<string> priorityLogins = [];
            List<string> otherLogins = [];
            List<IReadOnlyList<string>> campaignLogins = [];
            foreach (DropsCampaign campaign in twitchCampaigns)
            {
                campaignLogins.Add(await _twitchLiveChannelApi
                    .GetEligibleLoginsAsync(campaign, allowDirectoryDiscovery: false, ct)
                    .ConfigureAwait(false));
            }

            foreach (IReadOnlyList<string> list in campaignLogins.OrderBy(x => x.Count))
            {
                foreach (string login in list)
                {
                    if (logins.Add(login))
                        (list.Count <= priorityLoginLimit ? priorityLogins : otherLogins).Add(login);
                }
            }

            if (logins.Count == 0)
            {
                _twitchStreamerMetadata = new Dictionary<string, LiveChannelSnapshot>(StringComparer.OrdinalIgnoreCase);
                Application.Current.Dispatcher.Invoke(() =>
                    TwitchStreamerMetadataChanged?.Invoke(_twitchStreamerMetadata));
                return;
            }

            await _twitchMetadataLock.WaitAsync(ct);
            try
            {
                await _twitchHelixService.RefreshChannelsAsync(priorityLogins, ct);

                // Show the short lists straight away; the long ones follow.
                if (otherLogins.Count > 0)
                {
                    IReadOnlyDictionary<string, LiveChannelSnapshot> early = _twitchHelixService.Snapshots;
                    _twitchStreamerMetadata = early;
                    Application.Current.Dispatcher.Invoke(() =>
                        TwitchStreamerMetadataChanged?.Invoke(early));

                    await _twitchHelixService.RefreshChannelsAsync(otherLogins, ct);
                }

                _twitchStreamerMetadata = _twitchHelixService.Snapshots;

                int liveCount = _twitchStreamerMetadata.Values.Count(s => s.IsLive);
                AppLogger.Debug(
                    "TwitchMetadata",
                    $"Refreshed {_twitchStreamerMetadata.Count}/{logins.Count} Twitch streamer snapshots ({liveCount} live).");
                AppLogger.Debug(
                    "TwitchMining",
                    $"Metadata refresh live={liveCount}/{logins.Count} - metadata counts live across ALL campaign streamers, not category-filtered.");

                IReadOnlyDictionary<string, LiveChannelSnapshot> published = _twitchStreamerMetadata;
                Application.Current.Dispatcher.Invoke(() =>
                    TwitchStreamerMetadataChanged?.Invoke(published));
            }
            finally
            {
                _twitchMetadataLock.Release();
            }
        }

        private void OnTwitchHelixSnapshotsChanged(IReadOnlyDictionary<string, LiveChannelSnapshot> snapshots)
        {
            _twitchStreamerMetadata = snapshots;
            Application.Current.Dispatcher.Invoke(() =>
                TwitchStreamerMetadataChanged?.Invoke(snapshots));
        }

        private void UpdateTwitchMinedChannelWatcher(string? login)
        {
            if (!UseHelixWatcher)
                return;

            AppLogger.Debug("TwitchMining", $"UpdateTwitchMinedChannelWatcher login={login ?? "(null)"} helixAuth={_twitchHelixService.IsAuthenticated}");

            if (!_twitchHelixService.IsAuthenticated)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await _twitchHelixService.SetMinedChannelWatcherAsync(login);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TwitchEventSub", $"Failed to update mined-channel watcher: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Gets eligible Twitch streamer logins for UI display (connect URLs or cached general-drop directory results).
        /// </summary>
        public IReadOnlyList<string> GetTwitchEligibleLoginsForCampaign(DropsCampaign campaign)
        {
            if (campaign.Platform != Platform.Twitch)
                return Array.Empty<string>();

            if (!campaign.AcceptsAnyChannel)
                return EligibleStreamerParser.ParseChannelLogins(campaign);

            if (_twitchLiveChannelApi is TwitchLiveChannelApi concrete)
                return concrete.GetCachedGeneralDropLogins(campaign.Id);

            return _twitchGeneralDropCache.Get(campaign.Id);
        }

        /// <summary>
        /// Gets eligible Kick streamer logins for UI display (connect URLs or cached general-drop directory results).
        /// </summary>
        public IReadOnlyList<string> GetKickEligibleLoginsForCampaign(DropsCampaign campaign)
        {
            if (campaign.Platform != Platform.Kick)
                return Array.Empty<string>();

            if (!campaign.IsGeneralDrop)
                return EligibleStreamerParser.ParseChannelLogins(campaign);

            if (_kickLiveChannelApi is KickLiveChannelApi concrete)
                return concrete.GetCachedGeneralDropLogins(campaign.Id);

            return _kickGeneralDropCache.Get(campaign.Id);
        }

        private void RefreshMiningServices()
        {
            _kickLiveChannelApi = new KickLiveChannelApi(() => KickWebView, _kickGeneralDropCache);
            _twitchLiveChannelApi = new TwitchLiveChannelApi(_twitchHelixService, () => TwitchWebView, _twitchGeneralDropCache);
            _kickStreamerSelector = new KickStreamerSelector(_kickLiveChannelApi, _lastMinedStreamers, () => EffectivePriorityStreamers);
            _twitchStreamerSelector = new TwitchStreamerSelector(_twitchLiveChannelApi, _lastMinedStreamers, () => EffectivePriorityStreamers);
            _twitchPageReader = new TwitchStreamPageReader(TwitchWebView, _webViewUiRunner, () => EffectiveTwitchLoopMode);
            _kickPageReader = new KickStreamPageReader(KickWebView, _webViewUiRunner, () => EffectiveKickLoopMode);
        }
        /// <summary>
        /// Updates the list of active campaigns based on the specified collection.
        /// </summary>
        /// <remarks>This method clears the current active campaigns and repopulates the list with
        /// eligible campaigns from the provided collection. The update is performed on the application's UI thread.
        /// After updating, the method initiates stream mining for the active campaigns.</remarks>
        /// <param name="campaigns">A collection of <see cref="DropsCampaign"/> objects to evaluate and update as active campaigns. Only
        /// campaigns that have progress to make, have started, and have not yet ended are considered.</param>
        /// <param name="twitchGqlService">The Twitch GraphQL service used for Twitch-specific mining operations, or null if unavailable.</param>
        /// <param name="startMining">true to begin or refresh stream mining after updating campaigns; otherwise, false.</param>
        /// <param name="knownGames">Every game the platforms listed, including ones without an active campaign, offered in the game filter.</param>
        public void UpdateCampaigns(
            IEnumerable<DropsCampaign> campaigns,
            IGqlService? twitchGqlService,
            bool startMining = true,
            IReadOnlyList<(Platform Platform, string Slug, string Name)>? knownGames = null)
        {
            _twitchGqlService = twitchGqlService;
            RefreshMiningServices();
            // Open reward campaigns travel with the drops campaigns: they are mined and tracked through the same lists, and
            // the inventory page tells them apart by IsRewardCampaign.
            List<DropsCampaign> allCampaigns = campaigns.ToList();

            lock (_campaignSnapshotSync)
            {
                _lastKnownCampaigns = [.. allCampaigns];
                _extraKnownGames = [.. knownGames ?? []];
            }

            Application.Current.Dispatcher.Invoke(() =>
            {
                UISettingsManager.Instance.UpdateAvailableGameFilterOptions([.. allCampaigns.Where(c => !c.IsRewardCampaign)], _extraKnownGames);

                List<DropsCampaign> activeCampaignsList = ActiveCampaignFilter.FilterForDisplay(allCampaigns, IsCampaignAllowed);

                ActiveCampaigns.Clear();
                foreach (DropsCampaign? c in activeCampaignsList)
                    ActiveCampaigns.Add(c);

                _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
            });

            ScheduleRewardWindowWake();
            SchedulePreloadTwitchGeneralDropDirectories();
            SchedulePreloadKickGeneralDropDirectories();
            ScheduleKickStreamerMetadataRefresh();
            ScheduleTwitchStreamerMetadataRefresh();

            if (startMining && !_isPaused)
                _ = StartMiningStreams(); // Fire and forget - will handle its own loop
        }

        /// <summary>
        /// Preloads directory logins for all general-drop Twitch campaigns (UI chips). Does not run during active mining re-evaluations.
        /// </summary>
        public void SchedulePreloadTwitchGeneralDropDirectories()
        {
            if (TwitchWebView is null)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    List<DropsCampaign> snapshot = await Application.Current.Dispatcher.InvokeAsync(() =>
                        ActiveCampaigns.Where(c => c.Platform == Platform.Twitch).ToList());

                    // Background preloads share the mining WebView: stand down while a mining pass is running or a
                    // stream is selected, otherwise they navigate it to a category page and the drop stops crediting.
                    await _twitchLiveChannelApi.PreloadGeneralDropDirectoriesAsync(
                        snapshot,
                        shouldAbort: () => _startMiningLock.CurrentCount == 0 || _currentTwitchLogin != null);

                    // Chips for general drops are built from the discovered logins; tell the UI now rather than
                    // after the live-status scan, which would otherwise leave the section hidden.
                    TwitchGeneralDropDiscoveryCompleted = true;
                    IReadOnlyDictionary<string, LiveChannelSnapshot> current = _twitchStreamerMetadata;
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        TwitchGeneralDropDiscoveryCompletedEvent?.Invoke();
                        TwitchStreamerMetadataChanged?.Invoke(current);
                    });

                    ScheduleTwitchStreamerMetadataRefresh();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("TwitchGeneralDrop", $"General-drop preload failed: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Preloads directory logins for all general-drop Kick campaigns (UI chips). Does not run during active mining re-evaluations.
        /// </summary>
        public void SchedulePreloadKickGeneralDropDirectories()
        {
            if (KickWebView is null)
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    List<DropsCampaign> snapshot = await Application.Current.Dispatcher.InvokeAsync(() =>
                        ActiveCampaigns.Where(c => c.Platform == Platform.Kick).ToList());

                    await _kickLiveChannelApi.PreloadGeneralDropDirectoriesAsync(
                        snapshot,
                        shouldAbort: () => _startMiningLock.CurrentCount == 0 || _currentKickLogin != null);

                    // Chips for general drops are built from the discovered logins; tell the UI now rather than
                    // after the (slow) live-status scan, which would otherwise leave the section hidden.
                    KickGeneralDropDiscoveryCompleted = true;
                    IReadOnlyDictionary<string, LiveChannelSnapshot> current = _kickStreamerMetadata;
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        KickGeneralDropDiscoveryCompletedEvent?.Invoke();
                        KickStreamerMetadataChanged?.Invoke(current);
                    });

                    ScheduleKickStreamerMetadataRefresh();
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("KickGeneralDrop", $"General-drop preload failed: {ex.Message}");
                }
            });
        }
        /// <summary>
        /// Stops all mining activity and detaches this engine from shared settings events.
        /// </summary>
        public void Dispose()
        {
            _isPaused = true;
            _startMiningCts?.Cancel();

            UISettingsManager.Instance.MiningPriorityModeChanged -= OnMiningPriorityModeChanged;
            UISettingsManager.Instance.GameWhitelistChanged -= OnGameWhitelistChanged;
            UISettingsManager.Instance.KickLevelFarmingChanged -= OnKickLevelFarmingChanged;
            UISettingsManager.Instance.PrioritizeBadgesChanged -= OnPrioritizeBadgesChanged;
            UISettingsManager.Instance.MineAnythingChanged -= OnMineAnythingChanged;
            UISettingsManager.Instance.MineRewardCampaignsChanged -= OnMineRewardCampaignsChanged;
            UISettingsManager.Instance.HeadOnlyMiningChanged -= OnHeadOnlyMiningChanged;
            _twitchHelixService.Authenticated -= OnTwitchHelixAuthenticated;
            _twitchHelixService.SnapshotsChanged -= OnTwitchHelixSnapshotsChanged;
            ConnectivityMonitor.Instance.ConnectionLost -= OnConnectionLost;
            ConnectivityMonitor.Instance.ConnectionRestored -= OnConnectionRestored;

            _recheckTimer?.Stop();
            _recheckTimer?.Dispose();
            _rewardWindowTimer?.Stop();
            _rewardWindowTimer?.Dispose();
            _streamHealthMonitor.Dispose();
            _liveProgressTimer.Dispose();
            _progressVerifyTimer.Dispose();
            _kickLevelTimer.Dispose();
            _kickMetadataTimer.Dispose();
            _twitchMetadataTimer.Dispose();

            UpdateTwitchMinedChannelWatcher(null);
            UseHelixWatcher = false;
        }

        private int _awaitingConnection;

        /// <summary>
        /// Called when the connection drops: abandons the running selection (which would otherwise hang on dead
        /// requests while holding the mining lock) and parks the miner until <see cref="OnConnectionRestored"/>.
        /// </summary>
        private void OnConnectionLost()
        {
            if (_isPaused)
                return;

            bool wasActive = _recheckTimer != null
                || _currentKickLogin != null
                || _currentTwitchLogin != null
                || _startMiningLock.CurrentCount == 0;
            if (!wasActive)
                return;

            AppLogger.Warn("Miner", "Connection lost; suspending mining until it returns.");
            Interlocked.Exchange(ref _awaitingConnection, 1);

            _startMiningCts?.Cancel();
            _recheckTimer?.Stop();
            // Offline, every channel looks "not live"; the health check would only force pointless re-evaluations.
            _streamHealthMonitor.Stop();

            MinerStatusChanged?.Invoke("Offline");
        }

        /// <summary>
        /// Called when the connection is back: restarts stream selection if mining was suspended by a loss.
        /// </summary>
        private async void OnConnectionRestored()
        {
            if (Volatile.Read(ref _awaitingConnection) == 0)
                return;

            try
            {
                // Let DNS, DHCP and the VPN/wifi stack settle before hitting Kick again.
                await Task.Delay(TimeSpan.FromSeconds(3));

                if (_isPaused || !ConnectivityMonitor.Instance.IsOnline)
                    return; // Dropped again; the flag stays set for the next restore.

                if (Interlocked.Exchange(ref _awaitingConnection, 0) == 0)
                    return;

                AppLogger.Info("Miner", "Connection restored; restarting mining.");
                await StartMiningStreams(true);
            }
            catch (OperationCanceledException ex)
            {
                AppLogger.Warn("Miner", $"Restart after reconnect canceled: {ex.Message}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("Miner", "Restart after reconnect failed; retrying in 5 minutes.", ex);
                MinerStatusChanged?.Invoke("Retrying");
                ScheduleRecheck(FailedStartRetryDelayMs);
            }
        }

        /// <summary>
        /// Temporarily pauses stream mining and waits for any active mine cycle to exit.
        /// </summary>
        public async Task PauseMiningAsync()
        {
            _isPaused = true;
            _startMiningCts?.Cancel();

            _recheckTimer?.Stop();
            _streamHealthMonitor.Stop();
            _liveProgressTimer.Stop();
            _progressVerifyTimer.Stop();
            _kickLevelTimer.Stop();
            UpdateTwitchMinedChannelWatcher(null);

            await _startMiningLock.WaitAsync();
            _startMiningLock.Release();
        }
        /// <summary>
        /// Resumes stream mining if it was previously paused.
        /// </summary>
        public async Task ResumeMiningAsync()
        {
            if (!_isPaused)
                return;

            _isPaused = false;
            await StartMiningStreams();
        }
        /// <summary>
        /// Initiates monitoring of active campaign streams to progress eligible rewards on supported platforms.
        /// </summary>
        /// <remarks>This method evaluates all active campaigns and begins mining streams on platforms
        /// such as Twitch and Kick if progress can be made. It periodically re-evaluates which streams to mine based
        /// on reward progress and campaign status. If no campaigns are eligible for progress, stream monitoring is
        /// stopped. The method is safe to call repeatedly; any previous monitoring timers are stopped and disposed
        /// before starting new ones.</remarks>
        /// <param name="restartedInternally">true when mining is being restarted by an internal state change rather than an external refresh.</param>
        /// <returns>A task that represents the asynchronous operation of starting and managing stream monitoring.</returns>
        public async Task StartMiningStreams(bool restartedInternally = false)
        {
            await _startMiningLock.WaitAsync();
            CancellationToken token = CancellationToken.None;
            try
            {
                VerboseLog("StartMining",
                    $"ENTERING StartMiningStreams | restarted={restartedInternally} | " +
                    $"paused={_isPaused} | activeCampaigns={ActiveCampaigns.Count} | " +
                    $"twitchCurrent={_selection.CurrentTwitchCampaign?.Id ?? "null"} | " +
                    $"kickCurrent={_selection.CurrentKickCampaign?.Id ?? "null"} | " +
                    $"twitchSeconds={_twitchProgress.MinedSeconds} | twitchApplied={_twitchProgress.AppliedMinuteBucket}");

                if (_isPaused)
                {
                    AppLogger.Warn("TwitchMining", "StartMiningStreams ABORT - miner is paused.");
                    return;
                }

                _startMiningCts?.Cancel();
                _startMiningCts = new CancellationTokenSource();
                token = _startMiningCts.Token;

                // Immediately stop the live progress timer to prevent ticks during unstable state
                _liveProgressTimer?.Stop();
                List<DropsCampaign> campaignSnapshot = Application.Current.Dispatcher.Invoke(() => ActiveCampaigns.ToList());

                // Reset current selections and progress
                TwitchChannelChanged?.Invoke(string.Empty);
                TwitchCampaignChanged?.Invoke(string.Empty, null, null);
                _twitchProgress.LastReportedDropId = null;
                TwitchDropChanged?.Invoke(string.Empty, null);
                RaiseProgress(Platform.Twitch, null, 0, 0);
                KickChannelChanged?.Invoke(string.Empty);
                KickCampaignChanged?.Invoke(string.Empty, null, null);
                _kickProgress.LastReportedDropId = null;
                KickDropChanged?.Invoke(string.Empty, null);
                RaiseProgress(Platform.Kick, null, 0, 0);
                _twitchProgress.SyncAppliedBucketFromMinedSeconds();
                _kickProgress.SyncAppliedBucketFromMinedSeconds();

                VerboseLog("StartMining", $"AFTER reset | twitchApplied={_twitchProgress.AppliedMinuteBucket} | kickApplied={_kickProgress.AppliedMinuteBucket}");

                int twitchActive = campaignSnapshot.Count(c => c.Platform == Platform.Twitch);
                int twitchWithProgress = campaignSnapshot.Count(c => c.Platform == Platform.Twitch && c.HasProgressToMake(EffectiveAutoClaim));
                int kickWithProgress = campaignSnapshot.Count(c => c.Platform == Platform.Kick && c.HasProgressToMake(EffectiveAutoClaim));
                AppLogger.Debug(
                    "TwitchMining",
                    $"StartMiningStreams gates helixAuth={_twitchHelixService.IsAuthenticated} " +
                    $"twitchWebView={(TwitchWebView is null ? "null" : "ok")} kickWebView={(KickWebView is null ? "null" : "ok")} " +
                    $"twitchActive={twitchActive} twitchWithProgress={twitchWithProgress} kickWithProgress={kickWithProgress}");

                AppLogger.Debug("Miner", $"StartMiningStreams invoked. restartedInternally={restartedInternally}, activeCampaigns={ActiveCampaigns.Count}, paused={_isPaused}");

                if (!restartedInternally)
                    MinerStatusChanged?.Invoke("Starting");
                else
                    MinerStatusChanged?.Invoke("Evaluating");

                _recheckTimer?.Stop();
                _streamHealthMonitor.Stop();
                _recheckTimer?.Dispose();
                _recheckTimer = null;

                bool hadTwitchStream = _currentTwitchLogin != null;
                bool hadKickStream = _currentKickLogin != null;

                _selection.CurrentTwitchCampaign = null;
                _selection.CurrentKickCampaign = null;
                _currentTwitchLogin = null;
                _currentKickLogin = null;
                UpdateTwitchMinedChannelWatcher(null);

                if (!restartedInternally && TwitchWebView is not null)
                {
                    AppLogger.Debug("TwitchMining", "StartMiningStreams preloading general-drop directories before campaign selection.");
                    await _twitchLiveChannelApi.PreloadGeneralDropDirectoriesAsync(campaignSnapshot, token).WaitAsync(token);
                }

                if (!restartedInternally && KickWebView is not null)
                {
                    AppLogger.Debug("KickMining", "StartMiningStreams preloading general-drop directories before campaign selection.");
                    await _kickLiveChannelApi.PreloadGeneralDropDirectoriesAsync(campaignSnapshot, token).WaitAsync(token);
                }

                MiningOrchestratorResult result = await _miningOrchestrator.RunAsync(
                    campaignSnapshot,
                    _twitchGqlService,
                    TwitchWebView,
                    KickWebView,
                    SelectBestCampaign,
                    campaign => _twitchStreamerSelector!.SelectUrlAsync(campaign),
                    campaign => _kickStreamerSelector!.SelectUrlAsync(campaign),
                    (login, campaign) => _twitchLiveChannelApi.IsChannelEligibleAsync(login, campaign),
                    (login, campaign) => _kickLiveChannelApi.IsChannelEligibleAsync(login, campaign),
                    async url => await await Application.Current.Dispatcher.InvokeAsync(async () => await TwitchWebView!.NavigateAsync(url)),
                    async url => await await Application.Current.Dispatcher.InvokeAsync(async () => await KickWebView!.NavigateAsync(url)),
                    () => _twitchPageReader!.PrepareForMiningAsync(token),
                    () => _kickPageReader!.PrepareForMiningAsync(token),
                    _lastMinedStreamers,
                    (campaign, login) =>
                    {
                        TwitchChannelChanged?.Invoke(login);
                        TwitchCampaignChanged?.Invoke(campaign.Name, campaign.GameImageUrl, campaign.GameName);
                    },
                    (campaign, login) =>
                    {
                        KickChannelChanged?.Invoke(login);
                        KickCampaignChanged?.Invoke(campaign.Name, campaign.GameImageUrl, campaign.GameName);
                    },
                    (campaignId, rewardId) => _campaignUpdater.MarkRewardClaimed(ActiveCampaigns, _selection, campaignId, rewardId),
                    () => _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection),
                    EffectiveKickLevelFarming,
                    EffectiveAutoClaim,
                    Account,
                    MarkTwitchCampaignUntracked,
                    ApplyTwitchServerProgress,
                    IsTwitchCampaignCoolingDown,
                    () => Application.Current.Dispatcher.Invoke(() => ActiveCampaigns.ToList()),
                    token).WaitAsync(token);

                // A platform that was streaming but has nothing selected now must stop playing (and earning watch time).
                if (!token.IsCancellationRequested)
                {
                    if (hadKickStream && result.Kick == null && KickWebView is { } kickHost)
                        await StopStreamAsync(kickHost);

                    if (hadTwitchStream && result.Twitch == null && TwitchWebView is { } twitchHost)
                        await StopStreamAsync(twitchHost);
                }

                if (!result.CompletedSelectionCycle)
                {
                    AppLogger.Warn(
                        "TwitchMining",
                        $"StartMiningStreams incomplete cycle minerStatus={result.MinerStatus} - no stream selected.");
                    MinerStatusChanged?.Invoke(result.MinerStatus);
                    _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
                    return;
                }

                if (token.IsCancellationRequested)
                {
                    AppLogger.Warn("TwitchMining", "StartMiningStreams ABORT - cancellation requested after orchestrator.");
                    return;
                }

                AppLogger.Debug(
                    "TwitchMining",
                    $"StartMiningStreams applying results twitch={(result.Twitch is null ? "null" : $"{result.Twitch.Login}@{result.Twitch.Campaign.Name}")} " +
                    $"kick={(result.Kick is null ? "null" : $"{result.Kick.Login}@{result.Kick.Campaign.Name}")} minerStatus={result.MinerStatus}");

                ApplyPlatformMiningResult(result.Twitch, Platform.Twitch);
                ApplyPlatformMiningResult(result.Kick, Platform.Kick);

                StartStreamHealthMonitoring();

                _liveProgressTimer?.Start();
                _progressVerifyTimer.Start();
                if (_selection.CurrentKickCampaign != null)
                {
                    _kickLevelTimer.Start();
                    ScheduleKickLevelRefresh();
                }
                else
                {
                    _kickLevelTimer.Stop();
                }
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(45));
                    ScheduleServerProgressVerification();
                });

                DateTime nextCheckAt = result.NextCheckAt;
                double delayMs = Math.Max((nextCheckAt - DateTime.Now).TotalMilliseconds, 60000);
                ScheduleRecheck(delayMs);

                AppLogger.Debug("Miner", $"[DropsInventoryManager] Next stream re-evaluation in ~{delayMs / 60000:F1} minutes at {nextCheckAt:u}");
                AppLogger.Debug("Miner", $"Next re-evaluation in {delayMs / 1000:F0}s at {nextCheckAt:u}. twitchSelected={_selection.CurrentTwitchCampaign != null}, kickSelected={_selection.CurrentKickCampaign != null}");

                MinerStatusChanged?.Invoke(result.MinerStatus);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
            {
                // Anything that escapes selection (a Helix 400, a network timeout, a WebView error) used to leave the
                // status on "Starting" with the recheck timer already stopped, so mining never tried again.
                // A cancel of this run's own token means a newer run or a pause took over, so that still propagates.
                AppLogger.Error("Miner", $"StartMiningStreams failed; retrying in {FailedStartRetryDelayMs / 60000:F0} minutes.", ex);
                MinerStatusChanged?.Invoke("Retrying");
                ScheduleRecheck(FailedStartRetryDelayMs);
            }
            finally
            {
                _startMiningLock.Release();
            }
        }

        private const double FailedStartRetryDelayMs = 5 * 60 * 1000;

        /// <summary>
        /// Replaces the stream re-evaluation timer so <see cref="StartMiningStreams"/> runs again after <paramref name="delayMs"/>.
        /// </summary>
        /// <summary>
        /// Wakes the miner when the earliest waiting daily reward opens its next window, so a campaign that was set aside
        /// until then is picked up again without waiting for the next scheduled re-evaluation.
        /// </summary>
        private void ScheduleRewardWindowWake()
        {
            DateTimeOffset? next = Application.Current.Dispatcher.Invoke(() => ActiveCampaigns
                .SelectMany(c => c.Rewards)
                .Where(r => r.IsWaiting)
                .Select(r => r.AvailableAt)
                .Min());

            _rewardWindowTimer?.Stop();
            _rewardWindowTimer?.Dispose();
            _rewardWindowTimer = null;

            if (next is not { } wakeAt)
                return;

            // A few seconds past the expiry, so Twitch has rolled its window over by the time the stream is picked again.
            double delayMs = Math.Max(5000, (wakeAt - DateTimeOffset.Now).TotalMilliseconds + 5000);
            List<string> waiting = Application.Current.Dispatcher.Invoke(() => ActiveCampaigns
                .Where(c => c.Rewards.Any(r => r.IsWaiting))
                .Select(c => $"{c.Name} ({c.Rewards.Count(r => r.IsWaiting)} waiting)")
                .ToList());
            AppLogger.Info("Miner", $"Reward window: daily rewards are waiting [{string.Join(", ", waiting)}]; mining them is held until {wakeAt.ToLocalTime():HH:mm:ss}.");

            System.Timers.Timer timer = new(delayMs) { AutoReset = false };
            timer.Elapsed += async (_, _) =>
            {
                AppLogger.Info("Miner", "Reward window opened; re-evaluating streams for the waiting daily rewards.");
                try
                {
                    await StartMiningStreams(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppLogger.Error("Miner", "Re-evaluation after the reward window opened failed.", ex);
                }
            };

            _rewardWindowTimer = timer;
            timer.Start();
        }

        private void ScheduleRecheck(double delayMs)
        {
            _recheckTimer?.Stop();
            _recheckTimer?.Dispose();

            _recheckTimer = new System.Timers.Timer(delayMs);
            _recheckTimer.Elapsed += async (_, _) =>
            {
                _recheckTimer?.Stop();
                AppLogger.Debug("Miner", "[DropsInventoryManager] Re-evaluating streams for active campaigns.");
                AppLogger.Debug("Miner", "Scheduled re-evaluation triggered.");
                try
                {
                    await StartMiningStreams(true);
                }
                catch (OperationCanceledException ex)
                {
                    AppLogger.Warn("Miner", $"Scheduled re-evaluation canceled (network timeout or superseded): {ex.Message}");
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Miner", "Scheduled re-evaluation failed.", ex);
                }
            };
            _recheckTimer.AutoReset = false;
            _recheckTimer.Start();
        }
        /// <summary>
        /// Applies a platform mining result to current selection state and raises initial progress events.
        /// </summary>
        private void ApplyPlatformMiningResult(PlatformMiningResult? result, Platform platform)
        {
            if (result == null)
            {
                if (platform == Platform.Twitch)
                    AppLogger.Warn("TwitchMining", "ApplyPlatformMiningResult Twitch=null - no stream will be watched.");
                return;
            }

            MiningBaseline baseline = result.Baseline;
            PlatformProgressState progress = platform == Platform.Twitch ? _twitchProgress : _kickProgress;

            switch (platform)
            {
                case Platform.Twitch:
                    _selection.CurrentTwitchCampaign = result.Campaign;
                    _currentTwitchLogin = result.Login;
                    _lastKnownTwitchOnlineState = true;
                    UpdateTwitchMinedChannelWatcher(result.Login);
                    progress.ApplyBaseline(baseline);

                    VerboseLog("SelectionBaseline",
                        $"Twitch baseline SET | campaignId={result.Campaign.Id} | minedSeconds={progress.MinedSeconds} | dropMinedSeconds={progress.DropMinedSeconds} | appliedBucket={progress.AppliedMinuteBucket}");
                    VerboseLog("SelectionBaseline",
                        $"Twitch campaignId={result.Campaign.Id}, campaignMinedSecondsBaseline={progress.MinedSeconds}, dropMinedSecondsBaseline={progress.DropMinedSeconds}, nextRewardId={baseline.NextReward?.Id ?? "none"}, unclaimedRewards={result.Campaign.Rewards.Count(r => !r.IsClaimed)}");

                    byte twitchCampPct = MiningProgressCalculator.CalculateLiveCampaignProgress(result.Campaign);
                    byte twitchDropPct = MiningProgressCalculator.CalculateLiveDropProgress(result.Campaign, progress.DropMinedSeconds);
                    RaiseProgress(Platform.Twitch, result.Campaign, twitchCampPct, twitchDropPct);
                    LiveProgressTracker.RaiseDropChangedIfNeeded(baseline.NextReward, progress, reward =>
                        TwitchDropChanged?.Invoke(reward?.Name ?? string.Empty, reward?.ImageUrl));
                    break;

                case Platform.Kick:
                    _selection.CurrentKickCampaign = result.Campaign;
                    _currentKickLogin = result.Login;
                    _lastKnownKickOnlineState = true;
                    progress.ApplyBaseline(baseline);

                    VerboseLog("SelectionBaseline",
                        $"Kick campaignId={result.Campaign.Id}, campaignMinedSecondsBaseline={progress.MinedSeconds}, dropMinedSecondsBaseline={progress.DropMinedSeconds}, nextRewardId={baseline.NextReward?.Id ?? "none"}, unclaimedRewards={result.Campaign.Rewards.Count(r => !r.IsClaimed)}");

                    byte kickCampPct = MiningProgressCalculator.CalculateLiveCampaignProgress(result.Campaign);
                    byte kickDropPct = MiningProgressCalculator.CalculateLiveDropProgress(result.Campaign, progress.DropMinedSeconds);
                    RaiseProgress(Platform.Kick, result.Campaign, kickCampPct, kickDropPct);
                    LiveProgressTracker.RaiseDropChangedIfNeeded(baseline.NextReward, progress, reward =>
                        KickDropChanged?.Invoke(reward?.Name ?? string.Empty, reward?.ImageUrl));
                    break;
            }

            _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
        }

        /// <summary>
        /// Fetches the channels this Kick account follows.
        /// </summary>
        /// <returns>The followed logins, or <see langword="null"/> when the account is not signed in or the request failed.</returns>
        public async Task<IReadOnlyList<string>?> FetchKickFollowedChannelsAsync() =>
            KickWebView is { } host ? await KickFollowedChannelsClient.FetchAsync(host) : null;

        /// <summary>
        /// Refreshes the Kick viewer level on the UI dispatcher, skipping when a refresh is already in flight.
        /// </summary>
        private void ScheduleKickLevelRefresh()
        {
            if (_isPaused || KickWebView is not { } host || _selection.CurrentKickCampaign == null)
                return;

            if (Interlocked.CompareExchange(ref _kickLevelRefreshing, 1, 0) != 0)
                return;

            _ = Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    KickLevelProgress? level = await KickLevelClient.FetchAsync(host);
                    if (level != null)
                        KickLevelChanged?.Invoke(level);
                }
                finally
                {
                    Interlocked.Exchange(ref _kickLevelRefreshing, 0);
                }
            });
        }

        /// <summary>
        /// Checks the Kick daily reward (about once a minute, while a Kick stream is watched) and claims it once
        /// its watch time is reached. Gives up on a challenge after a few failed claims.
        /// </summary>
        private void ScheduleKickDailyCheck()
        {
            if (_isPaused || KickWebView is not { } host || _selection.CurrentKickCampaign == null)
                return;

            if (DateTime.Now - _lastKickDailyCheck < KickDailyCheckInterval)
                return;

            if (Interlocked.CompareExchange(ref _kickDailyChecking, 1, 0) != 0)
                return;

            _lastKickDailyCheck = DateTime.Now;

            _ = Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    int? streakDays = await KickDailyRewardClient.FetchStreakDaysAsync(host);
                    IReadOnlyList<KickChallenge>? challenges = await KickDailyRewardClient.FetchAllAsync(host);
                    KickChallenge? daily = challenges?.FirstOrDefault(c => c.IsDaily);
                    KickDailyChanged?.Invoke(streakDays, daily);

                    if (challenges == null || challenges.Count == 0)
                    {
                        AppLogger.Debug("KickDaily", "No challenges returned.");
                        return;
                    }

                    foreach (KickChallenge c in challenges)
                        AppLogger.Debug("KickDaily", $"Challenge '{c.Name}' id={c.Id} recurrence={c.Recurrence} status={c.Status} progress={c.Progress}/{c.Threshold} streak={streakDays?.ToString() ?? "?"}.");

                    if (!EffectiveKickDailyClaim)
                        return;

                    // Claims the daily reward and any seasonal/event crate (e.g. "Sunset Reward Case") that is ready.
                    bool claimedAny = false;
                    foreach (KickChallenge challenge in challenges.Where(c => c.IsClaimable))
                    {
                        // Counted per window: Kick reuses the challenge id for every daily/weekly repeat.
                        int attempts = _kickClaimAttempts.GetValueOrDefault(challenge.WindowKey);
                        if (attempts >= KickDailyMaxClaimAttempts)
                            continue;

                        _kickClaimAttempts[challenge.WindowKey] = attempts + 1;
                        if (await KickDailyRewardClient.ClaimAsync(host, challenge))
                        {
                            _kickClaimAttempts.Remove(challenge.WindowKey);
                            AppLogger.Info("KickDaily", $"Claimed Kick reward '{challenge.Name}'.");
                            claimedAny = true;
                        }
                    }

                    if (claimedAny)
                    {
                        KickDailyChanged?.Invoke(
                            await KickDailyRewardClient.FetchStreakDaysAsync(host),
                            await KickDailyRewardClient.FetchDailyAsync(host));
                    }
                    else if (challenges.Any(c => c.IsClaimable && _kickClaimAttempts.GetValueOrDefault(c.WindowKey) < KickDailyMaxClaimAttempts))
                        _lastKickDailyCheck = DateTime.MinValue;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("KickDaily", $"Daily reward check failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _kickDailyChecking, 0);
                }
            });
        }

        /// <summary>
        /// Debounces a background server progress verification pass for currently mined campaigns.
        /// </summary>
        private void ScheduleServerProgressVerification()
        {
            if (_isPaused || !_liveProgressTimer.Enabled)
            {
                AppLogger.Debug("ProgressSync", $"Schedule SKIP - paused={_isPaused}, liveProgressTimerEnabled={_liveProgressTimer.Enabled}.");
                return;
            }

            if (Interlocked.CompareExchange(ref _progressVerifyScheduled, 1, 0) != 0)
            {
                AppLogger.Debug("ProgressSync", "Schedule SKIP - a verification pass is already in flight.");
                return;
            }

            AppLogger.Debug("ProgressSync", "Schedule OK - dispatching VerifyServerProgressAsync.");
            _ = Application.Current.Dispatcher.InvokeAsync(VerifyServerProgressAsync);
        }

        /// <summary>
        /// Fetches server progress for the currently mined campaigns and realigns local counters when they differ.
        /// </summary>
        /// <remarks>Runs on the UI dispatcher. Uses non-navigating fetch paths so mining WebViews stay on stream.</remarks>
        private async Task VerifyServerProgressAsync()
        {
            try
            {
                await _progressVerifyLock.WaitAsync();
                if (_isPaused || !_liveProgressTimer.Enabled)
                {
                    AppLogger.Debug("ProgressSync", $"Verify SKIP - paused={_isPaused}, liveProgressTimerEnabled={_liveProgressTimer.Enabled}.");
                    return;
                }

                DropsCampaign? twitchCampaign = _selection.CurrentTwitchCampaign;
                DropsCampaign? kickCampaign = _selection.CurrentKickCampaign;
                if (twitchCampaign == null && kickCampaign == null)
                {
                    AppLogger.Debug("ProgressSync", "Verify SKIP - no campaign currently selected on either platform.");
                    return;
                }

                AppLogger.Debug(
                    "ProgressSync",
                    $"Verify START twitchCampaignId={twitchCampaign?.Id ?? "null"} kickCampaignId={kickCampaign?.Id ?? "null"} " +
                    $"twitchGqlAvailable={_twitchGqlService != null} kickWebViewAvailable={KickWebView != null}");

                TwitchServerProgress twitchServer = TwitchServerProgress.Unavailable;
                IReadOnlyDictionary<string, IReadOnlyList<DropsReward>> kickProgress = new Dictionary<string, IReadOnlyList<DropsReward>>();

                if (twitchCampaign != null && _twitchGqlService != null)
                    twitchServer = await ServerProgressFetcher.FetchTwitchProgressAsync(_twitchGqlService, [twitchCampaign]);
                else if (twitchCampaign != null)
                    AppLogger.Debug("ProgressSync", "Twitch fetch SKIP - no Twitch GQL service available.");

                if (kickCampaign != null && KickWebView != null)
                    kickProgress = await ServerProgressFetcher.FetchKickRewardProgressAsync(KickWebView, [kickCampaign]);
                else if (kickCampaign != null)
                    AppLogger.Debug("ProgressSync", "Kick fetch SKIP - KickWebView is null.");

                IReadOnlyDictionary<string, IReadOnlyList<DropsReward>> twitchProgress = twitchServer.Campaigns;
                bool twitchUntracked = false;

                AppLogger.Debug(
                    "ProgressSync",
                    $"Fetch results twitchEntries={twitchProgress.Count} kickEntries={kickProgress.Count}");

                bool twitchChanged = false;
                bool kickChanged = false;

                if (twitchCampaign != null)
                {
                    if (twitchProgress.TryGetValue(twitchCampaign.Id, out IReadOnlyList<DropsReward>? twitchRewards))
                    {
                        ClearTwitchCampaignUntracked(twitchCampaign.Id);

                        if (MiningProgressReconciler.TryReconcile(twitchCampaign, twitchRewards, _twitchProgress, out DropsCampaign updatedTwitch))
                            twitchChanged = ApplyReconciledCampaign(updatedTwitch, Platform.Twitch);
                        else
                            AppLogger.Debug("ProgressSync", $"Twitch reconcile found no drift for campaignId={twitchCampaign.Id}.");
                    }
                    else
                    {
                        AppLogger.Debug("ProgressSync", $"Twitch campaignId={twitchCampaign.Id} not present in server response (entries={twitchProgress.Count}, serverAnswered={twitchServer.Succeeded}).");

                        // Only an actual answer from Twitch counts; a failed or skipped query says nothing.
                        if (twitchServer.Succeeded)
                            twitchUntracked = NoteTwitchCampaignAbsent(twitchCampaign);
                    }
                }

                if (kickCampaign != null)
                {
                    if (kickProgress.TryGetValue(kickCampaign.Id, out IReadOnlyList<DropsReward>? kickRewards))
                    {
                        if (MiningProgressReconciler.TryReconcile(kickCampaign, kickRewards, _kickProgress, out DropsCampaign updatedKick))
                            kickChanged = ApplyReconciledCampaign(updatedKick, Platform.Kick);
                        else
                            AppLogger.Debug("ProgressSync", $"Kick reconcile found no drift for campaignId={kickCampaign.Id}.");
                    }
                    else
                    {
                        AppLogger.Debug("ProgressSync", $"Kick campaignId={kickCampaign.Id} not present in server response (entries={kickProgress.Count}).");
                    }
                }

                if (twitchChanged || kickChanged)
                    AppLogger.Info("ProgressSync", "Progress synced with server.");
                else
                    AppLogger.Debug("ProgressSync", "Verify DONE - no changes applied.");

                // Move on to a campaign that does earn (or back to this one if it is all there is).
                if (twitchUntracked)
                    _ = StartMiningStreams(true);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ProgressSync", $"Server progress verification failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _progressVerifyScheduled, 0);
                _progressVerifyLock.Release();
            }
        }

        /// <summary>
        /// Whether a Twitch campaign is currently deprioritised because Twitch was found not to credit watch time for it.
        /// </summary>
        private bool IsTwitchCampaignCoolingDown(DropsCampaign campaign)
        {
            if (campaign.Platform != Platform.Twitch)
                return false;

            lock (_twitchUntracked)
                return _twitchUntracked.TryGetValue(campaign.Id, out (DateTime Until, int Strikes) entry) && entry.Until > DateTime.Now;
        }

        /// <summary>
        /// Forgets any untracked state for a campaign Twitch is (again) reporting progress for.
        /// </summary>
        private void ClearTwitchCampaignUntracked(string campaignId)
        {
            if (_twitchAbsentCampaignId == campaignId)
            {
                _twitchAbsentCampaignId = null;
                _twitchAbsentVerifies = 0;
            }

            lock (_twitchUntracked)
                _twitchUntracked.Remove(campaignId);
        }

        /// <summary>
        /// Counts one successful inventory check that found no record of the mined Twitch campaign.
        /// </summary>
        /// <returns><see langword="true"/> when the campaign has now been marked untracked and mining should be re-evaluated.</returns>
        private bool NoteTwitchCampaignAbsent(DropsCampaign campaign)
        {
            if (_twitchAbsentCampaignId != campaign.Id)
            {
                _twitchAbsentCampaignId = campaign.Id;
                _twitchAbsentVerifies = 0;
            }

            _twitchAbsentVerifies++;
            AppLogger.Debug("ProgressSync", $"Twitch campaignId={campaign.Id} absent from inventory {_twitchAbsentVerifies}/{TwitchAbsentVerifyLimit} consecutive checks.");

            if (_twitchAbsentVerifies < TwitchAbsentVerifyLimit)
                return false;

            _twitchAbsentVerifies = 0;

            // Already deprioritised and still being mined means it is the only thing left to watch; leave it running
            // rather than restarting the stream every few minutes.
            if (IsTwitchCampaignCoolingDown(campaign))
            {
                MarkTwitchCampaignUntracked(campaign.Id);
                return false;
            }

            MarkTwitchCampaignUntracked(campaign.Id);
            return true;
        }

        /// <summary>
        /// Records that Twitch credits no watch time for a campaign: its uncredited local minutes are discarded and it is
        /// deprioritised for a while (1h, doubling on each repeat up to 6h) so other campaigns get mined first.
        /// </summary>
        private void MarkTwitchCampaignUntracked(string campaignId)
        {
            DateTime until;
            int strikes;

            lock (_twitchUntracked)
            {
                strikes = (_twitchUntracked.TryGetValue(campaignId, out (DateTime Until, int Strikes) entry) ? entry.Strikes : 0) + 1;
                until = DateTime.Now.AddHours(Math.Min(1 << Math.Min(strikes - 1, 3), 6));
                _twitchUntracked[campaignId] = (until, strikes);
            }

            DropsCampaign? existing = Application.Current.Dispatcher.Invoke(() =>
                ActiveCampaigns.FirstOrDefault(c => c.Platform == Platform.Twitch && c.Id == campaignId));

            AppLogger.Warn(
                "Miner",
                $"Twitch is not tracking any progress for campaign '{existing?.Name ?? campaignId}' ({campaignId}). " +
                $"Discarding locally counted minutes and deprioritising it until {until:HH:mm} (occurrence {strikes}).");

            if (existing == null)
                return;

            List<DropsReward> rewards = [.. existing.Rewards.Select(r => r.IsClaimed ? r : r with { ProgressMinutes = 0 })];
            DropsCampaign rolledBack = existing with { Rewards = rewards.AsReadOnly() };
            ReplaceTwitchCampaign(rolledBack);

            // Still being watched (nothing else to mine): restart the live counters from the corrected minutes.
            if (_selection.CurrentTwitchCampaign?.Id == campaignId)
                _twitchProgress.ApplyBaseline(MiningBaselineInitializer.Create(rolledBack));
        }

        /// <summary>
        /// Replaces a Twitch campaign's local reward progress with what Twitch itself reports.
        /// </summary>
        private void ApplyTwitchServerProgress(string campaignId, IReadOnlyList<DropsReward> serverRewards)
        {
            DropsCampaign? existing = Application.Current.Dispatcher.Invoke(() =>
                ActiveCampaigns.FirstOrDefault(c => c.Platform == Platform.Twitch && c.Id == campaignId));

            if (existing == null)
                return;

            if (MiningProgressReconciler.TryReconcile(existing, serverRewards, _twitchProgress, out DropsCampaign updated))
                ReplaceTwitchCampaign(updated);
        }

        /// <summary>
        /// Swaps a Twitch campaign in <see cref="ActiveCampaigns"/> for an updated copy, keeping the selection in sync.
        /// </summary>
        private void ReplaceTwitchCampaign(DropsCampaign updatedCampaign)
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                DropsCampaign? existing = ActiveCampaigns.FirstOrDefault(c => c.Platform == Platform.Twitch && c.Id == updatedCampaign.Id);
                int index = existing == null ? -1 : ActiveCampaigns.IndexOf(existing);
                if (index < 0)
                    return;

                ActiveCampaigns[index] = updatedCampaign;

                if (_selection.CurrentTwitchCampaign?.Id == updatedCampaign.Id)
                    _selection.CurrentTwitchCampaign = updatedCampaign;

                _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
            });

            ScheduleRewardWindowWake();
        }

        /// <summary>
        /// Writes a reconciled campaign into <see cref="ActiveCampaigns"/> and raises updated progress events.
        /// </summary>
        /// <param name="updatedCampaign">Campaign with server-aligned reward progress.</param>
        /// <param name="platform">Platform whose progress events should be raised.</param>
        /// <returns><see langword="true"/> when the campaign was found and applied to the active inventory.</returns>
        private bool ApplyReconciledCampaign(DropsCampaign updatedCampaign, Platform platform)
        {
            bool applied = false;

            Application.Current.Dispatcher.Invoke(() =>
            {
                DropsCampaign? existing = ActiveCampaigns.FirstOrDefault(c => c.Platform == platform && c.Id == updatedCampaign.Id);
                if (existing == null)
                    return;

                int index = ActiveCampaigns.IndexOf(existing);
                if (index < 0)
                    return;

                ActiveCampaigns[index] = updatedCampaign;

                if (platform == Platform.Twitch && _selection.CurrentTwitchCampaign?.Id == updatedCampaign.Id)
                    _selection.CurrentTwitchCampaign = updatedCampaign;
                else if (platform == Platform.Kick && _selection.CurrentKickCampaign?.Id == updatedCampaign.Id)
                    _selection.CurrentKickCampaign = updatedCampaign;

                _campaignUpdater.UpdateSelectionFlags(ActiveCampaigns, _selection);
                applied = true;
            });

            if (!applied)
                return false;

            ScheduleRewardWindowWake();

            PlatformProgressState progress = platform == Platform.Twitch ? _twitchProgress : _kickProgress;
            byte campPct = MiningProgressCalculator.CalculateLiveCampaignProgress(updatedCampaign);
            byte dropPct = MiningProgressCalculator.CalculateLiveDropProgress(updatedCampaign, progress.DropMinedSeconds);

            RaiseProgress(platform, updatedCampaign, campPct, dropPct);

            return true;
        }

        /// <summary>
        /// Begins periodic stream health monitoring via the live-channel APIs.
        /// </summary>
        private void StartStreamHealthMonitoring()
        {
            _streamHealthMonitor.Start(new StreamHealthMonitor.Host
            {
                IsTwitchEligibleAsync = async () => _selection.CurrentTwitchCampaign != null
                    && !string.IsNullOrWhiteSpace(_currentTwitchLogin)
                    && await _twitchLiveChannelApi.IsChannelEligibleAsync(_currentTwitchLogin, _selection.CurrentTwitchCampaign),
                IsKickEligibleAsync = async () => _selection.CurrentKickCampaign != null
                    && !string.IsNullOrWhiteSpace(_currentKickLogin)
                    && await _kickLiveChannelApi.IsChannelEligibleAsync(_currentKickLogin, _selection.CurrentKickCampaign),
                HasTwitchCampaignsWithProgress = () => ActiveCampaigns.Any(c => c.Platform == Platform.Twitch && c.HasProgressToMake(EffectiveAutoClaim)),
                HasKickCampaignsWithProgress = () => _selection.CurrentKickCampaign.IsLevelFarming()
                    || ActiveCampaigns.Any(c => c.Platform == Platform.Kick && c.HasProgressToMake(EffectiveAutoClaim)),
                GetLastKnownTwitchOnline = () => _lastKnownTwitchOnlineState,
                GetLastKnownKickOnline = () => _lastKnownKickOnlineState,
                SetLastKnownTwitchOnline = value => _lastKnownTwitchOnlineState = value,
                SetLastKnownKickOnline = value => _lastKnownKickOnlineState = value,
                RequestReevaluationAsync = () => StartMiningStreams(true),
                IsEvaluationInProgress = () => _startMiningLock.CurrentCount == 0,
                EnsureKickAudioOnlyAsync = () => _selection.CurrentKickCampaign != null
                    && !string.IsNullOrWhiteSpace(_currentKickLogin)
                    && _kickPageReader != null
                    ? _kickPageReader.EnsureAudioOnlyAsync(_currentKickLogin)
                    : Task.CompletedTask,
                EnsureTwitchAudioOnlyAsync = () => _selection.CurrentTwitchCampaign != null
                    && !string.IsNullOrWhiteSpace(_currentTwitchLogin)
                    && _twitchPageReader != null
                    ? _twitchPageReader.EnsureAudioOnlyAsync(_currentTwitchLogin)
                    : Task.CompletedTask,
                LogKickPlaybackDiagnosticsAsync = () => _selection.CurrentKickCampaign != null && _kickPageReader != null
                    ? _kickPageReader.LogPlaybackDiagnosticsAsync()
                    : Task.CompletedTask
            });
        }
        /// <summary>
        /// Selects the most optimal campaign from the provided list based on completion percentage and proximity to the
        /// next unclaimed reward.
        /// </summary>
        /// <remarks>This method prioritizes campaigns that are furthest along in completion. If there is
        /// a tie, it selects the campaign that requires the least additional time to claim its next reward. The method
        /// assumes that the input list contains at least one campaign; otherwise, an exception may be thrown.</remarks>
        /// <param name="campaigns">A list of available campaigns to evaluate. Cannot be null or empty.</param>
        /// <returns>The campaign that has the highest completion percentage. If multiple campaigns share the highest completion
        /// percentage, the campaign closest to earning its next unclaimed reward is selected.</returns>
        private Task<DropsCampaign?> SelectBestCampaign(List<DropsCampaign> campaigns)
        {
            CampaignSelectionResult result = CampaignPrioritizer.SelectBest(
                campaigns,
                _pinnedCampaignStore.CampaignId,
                EffectiveMiningPriority,
                EffectivePrioritizeBadges,
                EffectiveGamePriority);

            // The pin is shared across platforms, and a platform's candidate list (or a retry after a failed stream
            // check) may legitimately omit it, so only release it once the campaign has nothing left to mine.
            if (result.PinReleased && _pinnedCampaignStore.CampaignId is string pinnedId)
            {
                bool stillPursuable = Application.Current.Dispatcher.Invoke(() =>
                    ActiveCampaigns.Any(c => c.Id == pinnedId && c.HasProgressToMake(EffectiveAutoClaim)));

                if (!stillPursuable)
                    _pinnedCampaignStore.Clear();
                else
                    AppLogger.Debug("Selection", $"Pinned campaign '{pinnedId}' absent from this candidate list; keeping pin.");
            }

            if (result.Campaign is DropsCampaign picked)
            {
                AppLogger.Debug(
                    "TwitchMining",
                    $"SelectBestCampaign picked='{picked.Name}' platform={picked.Platform} slug='{picked.Slug}' " +
                    $"from {campaigns.Count} candidates mode={EffectiveMiningPriority}");
            }
            else
            {
                AppLogger.Warn("TwitchMining", $"SelectBestCampaign returned null from {campaigns.Count} candidates.");
            }

            return Task.FromResult(result.Campaign);
        }

    }
}