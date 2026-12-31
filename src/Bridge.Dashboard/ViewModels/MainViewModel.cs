using System.Collections.ObjectModel;
using Bridge.Core.Contracts;
using System.IO;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AdminApiClient _api = new();
    private bool _refreshing;
    private int _tick;

    public ObservableCollection<ConnectionRowDto> Connections { get; } = new();

    /// <summary>The version the dashboard was built as, so the footer cannot drift from the release.</summary>
    public string VersionLabel
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            var text = version is null ? "unknown" : version.ToString(3);
            return "v" + text + "  -  local admin API only";
        }
    }
    public ObservableCollection<PermissionRowDto> Permissions { get; } = new();
    public ObservableCollection<WaitingConfirmation> Waiting { get; } = new();

    /// <summary>Files that arrived from a paired device, newest first. Read from the journal, never a cache.</summary>
    public ObservableCollection<ReceivedFile> Transfers { get; } = new();

    /// <summary>The permissions that let a change through without asking, and their end times.</summary>
    public ObservableCollection<StandingGrantRow> Grants { get; } = new();

    /// <summary>Who may act through this bridge. The card that names the client on a waiting request names it here too.</summary>
    public ObservableCollection<ClientRow> Clients { get; } = new();

    private string _clientsHint = "";
    /// <summary>What the last revoke did, said in words: how many calls were in flight, and that the write did not finish.</summary>
    public string ClientsHint { get => _clientsHint; private set => Set(ref _clientsHint, value); }

    private string _grantTool = "";
    public string GrantTool { get => _grantTool; set => Set(ref _grantTool, value); }

    private string _grantTarget = "";
    public string GrantTarget { get => _grantTarget; set => Set(ref _grantTarget, value); }

    private string _grantMinutes = "60";
    public string GrantMinutes { get => _grantMinutes; set => Set(ref _grantMinutes, value); }

    private string _grantsHint = "";
    public string GrantsHint { get => _grantsHint; private set => Set(ref _grantsHint, value); }

    public RelayCommand CreateGrantCommand { get; private set; } = null!;

    /// <summary>Opens the inbox folder, so "a file arrived" is one click from being seen.</summary>
    public RelayCommand OpenInboxCommand { get; private set; } = null!;
    public ObservableCollection<TaskRowDto> Tasks { get; } = new();
    public ObservableCollection<LogRowDto> Log { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleTunnelCommand { get; }
    public RelayCommand SaveTunnelTokenCommand { get; }
    public RelayCommand RotateAdminTokenCommand { get; }
    public RelayCommand ClearTunnelTokenCommand { get; }
    public RelayCommand SaveTunnelHostnameCommand { get; }
    public RelayCommand ClearTunnelHostnameCommand { get; }
    public RelayCommand DownloadTunnelAgentCommand { get; }
    public RelayCommand CreatePairingCommand { get; }
    public RelayCommand CopyAgentPromptCommand { get; }
    public RelayCommand CopyMobileLinkCommand { get; }
    public RelayCommand RegenerateMobileLinkCommand { get; }
    public RelayCommand SignOutEveryPhoneCommand { get; }

    /// <summary>The switch that replaces a hand edit of bridge.config.json and a restart.</summary>
    public RelayCommand EnablePhonePageCommand { get; }
    public RelayCommand AddSavedTaskCommand { get; }
    /// <summary>Dark or light: the choice is his, and it outlives the window.</summary>
    public RelayCommand ToggleThemeCommand { get; }

    private string _theme = Bridge.Dashboard.Theme.ThemeManager.Dark;
    public string Theme => _theme;
    /// <summary>The word on the button: what pressing it gives you, not what you are looking at.</summary>
    public string ThemeButtonText => _theme == Bridge.Dashboard.Theme.ThemeManager.Light ? "Dark" : "Light";

    /// <summary>Applies the saved theme. Called once when the window opens.</summary>
    public void ApplySavedTheme()
    {
        _theme = Bridge.Dashboard.Theme.ThemeManager.Read(DataDirectory);
        Bridge.Dashboard.Theme.ThemeManager.Apply(_theme);
        Raise(nameof(Theme));
        Raise(nameof(ThemeButtonText));
    }

    private void ToggleTheme()
    {
        _theme = _theme == Bridge.Dashboard.Theme.ThemeManager.Light
            ? Bridge.Dashboard.Theme.ThemeManager.Dark
            : Bridge.Dashboard.Theme.ThemeManager.Light;
        Bridge.Dashboard.Theme.ThemeManager.Apply(_theme);
        Bridge.Dashboard.Theme.ThemeManager.Write(DataDirectory, _theme);
        Raise(nameof(Theme));
        Raise(nameof(ThemeButtonText));
    }
    /// <summary>The launcher: the window that says the bridge is not running is the window that starts it.</summary>
    public RelayCommand StartBridgeCommand { get; }

    /// <summary>Jumps to the Pairing &amp; Access tab, where a device is paired. The tab index is a constant beside Chat's.</summary>
    public RelayCommand OpenPairingCommand { get; private set; } = null!;

    /// <summary>Jumps to the Internet Access tab, where the tunnel is turned on or off.</summary>
    public RelayCommand OpenInternetAccessCommand { get; private set; } = null!;

    /// <summary>Where Pairing &amp; Access sits in the tab strip. The same test that guards ChatTabIndex guards these.</summary>
    public const int PairingTabIndex = 7;

    /// <summary>Where Internet Access sits in the tab strip.</summary>
    public const int InternetAccessTabIndex = 5;
    public ObservableCollection<string> Profiles { get; } = new();

    private bool _loadingProfile;

    public MainViewModel()
    {
        Outbox = new Bridge.Core.Data.ChatOutbox(SendQueuedAsync);
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        SendChatCommand = new RelayCommand(() => _ = SendChatAsync());
        AttachCommand = new RelayCommand(PickAttachment);
        ClearAttachmentCommand = new RelayCommand(ClearAttachment);
        ToggleTunnelCommand = new RelayCommand(() => _ = ToggleTunnelAsync());
        SaveTunnelTokenCommand = new RelayCommand(() => _ = SaveTunnelTokenAsync());
        RotateAdminTokenCommand = new RelayCommand(() => _ = RotateAdminTokenAsync());
        ClearTunnelTokenCommand = new RelayCommand(() => _ = ClearTunnelTokenAsync());
        SaveTunnelHostnameCommand = new RelayCommand(() => _ = SaveTunnelHostnameAsync());
        ClearTunnelHostnameCommand = new RelayCommand(() => _ = ClearTunnelHostnameAsync());
        DownloadTunnelAgentCommand = new RelayCommand(() => _ = DownloadTunnelAgentAsync());
        CreatePairingCommand = new RelayCommand(() => _ = CreatePairingAsync());
        CreateGrantCommand = new RelayCommand(() => _ = CreateGrantAsync());
        OpenInboxCommand = new RelayCommand(OpenInbox);
        CopyAgentPromptCommand = new RelayCommand(() => _ = CopyAgentPromptAsync());
        CopyMobileLinkCommand = new RelayCommand(() => _ = CopyMobileLinkAsync());
        RegenerateMobileLinkCommand = new RelayCommand(() => _ = RegenerateMobileLinkAsync());
        SignOutEveryPhoneCommand = new RelayCommand(() => _ = SignOutEveryPhoneAsync());
        EnablePhonePageCommand = new RelayCommand(() => _ = EnablePhonePageAsync());
        AddSavedTaskCommand = new RelayCommand(() => _ = AddSavedTaskAsync());
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        StartBridgeCommand = new RelayCommand(() => _ = StartBridgeAsync());
        OpenPairingCommand = new RelayCommand(() => SelectedTabIndex = PairingTabIndex);
        OpenInternetAccessCommand = new RelayCommand(() => SelectedTabIndex = InternetAccessTabIndex);
        DataDirectory = _api.DataDirectory;
        EndpointHint = _api.BaseUrl;
    }

    private bool _online;
    public bool IsOnline
    {
        get => _online;
        private set
        {
            if (!Set(ref _online, value)) return;
            Raise(nameof(StatusText));
            Raise(nameof(StatusBrush));
            Raise(nameof(IsOffline));
        }
    }

    /// <summary>True when the last status call did not reach the bridge, which is when the launcher card shows.</summary>
    public bool IsOffline => !IsOnline;

    private string _launcherMessage = "";
    /// <summary>What the launcher did, in a sentence. Empty until the button is pressed.</summary>
    public string LauncherMessage { get => _launcherMessage; private set => Set(ref _launcherMessage, value); }

    /// <summary>Where the window looked for the host, so a missing one is a path and not a mystery.</summary>
    public string LauncherLooked => "Looked for " + Bridge.Core.Runtime.BridgeLauncher.ServerExeName + " in " + AppContext.BaseDirectory;

    /// <summary>True when this build carries a host beside the window; the button is disabled when it does not.</summary>
    public bool CanStartBridge => Bridge.Core.Runtime.BridgeLauncher.Resolve(AppContext.BaseDirectory) is not null;

    public string StatusText => IsOnline ? "BRIDGE ONLINE" : "BRIDGE OFFLINE";
    public System.Windows.Media.Brush StatusBrush => Bridge.Dashboard.Theme.ThemeBrushes.Get(IsOnline ? "OkGreen" : "BadRed");

    private string _omniState = "not checked";
    public string OmniState { get => _omniState; private set => Set(ref _omniState, value); }

    public ObservableCollection<ChatRow> Chat { get; } = new();

    /// <summary>
    /// Messages the window has taken and the bridge has not confirmed yet. They are on screen while they are on their
    /// way, and one that fails stays there with its reason and a Retry instead of disappearing into a hint string.
    /// </summary>
    public Bridge.Core.Data.ChatOutbox Outbox { get; }

    private string _chatAttachPath = "";
    private string _chatAttachLabel = "";

    /// <summary>The file the next message will carry, or an empty string. Set by the Attach button.</summary>
    public string ChatAttachPath { get => _chatAttachPath; private set => Set(ref _chatAttachPath, value); }

    /// <summary>What the composer says about it: the name and size, or why it will not be sent.</summary>
    public string ChatAttachLabel { get => _chatAttachLabel; private set => Set(ref _chatAttachLabel, value); }

    public RelayCommand AttachCommand { get; private set; } = null!;
    public RelayCommand ClearAttachmentCommand { get; private set; } = null!;

    private string _chatText = "";
    private string _chatHint = "Say something to the agent. It reads this the next time it looks.";

    /// <summary>What the owner is typing.</summary>
    public string ChatText { get => _chatText; set => Set(ref _chatText, value); }

    public string ChatHint { get => _chatHint; private set => Set(ref _chatHint, value); }

    /// <summary>Every conversation the bridge knows about, newest first.</summary>
    public ObservableCollection<ChatThreadRow> ChatThreads { get; } = new();

    private int _chatUnread;

    /// <summary>
    /// How many messages are waiting in the conversation. It comes from the bridge, not from this window, which is
    /// what makes it survive the window being closed: the count is a fact about the database.
    /// </summary>
    public int ChatUnread
    {
        get => _chatUnread;
        private set
        {
            if (!Set(ref _chatUnread, value)) return;
            Raise(nameof(ChatTabHeader));
            Raise(nameof(WindowTitle));
        }
    }

    /// <summary>The Chat tab's own label: a count when there is one, so a closed window is not how a message is missed.</summary>
    public string ChatTabHeader => ChatUnread > 0 ? "Chat (" + ChatUnread + ")" : "Chat";

    /// <summary>The window title, with the count in it: the taskbar is where a person looks without opening anything.</summary>
    public string WindowTitle => Bridge.Core.Runtime.BridgeIdentity.DisplayName
        + (ChatUnread > 0 ? " - " + ChatUnread + (ChatUnread == 1 ? " new message" : " new messages") : "");

    /// <summary>The tab the window is showing, so the conversation is only marked read when it is actually on screen.</summary>
    public int SelectedTabIndex
    {
        get => _selectedTabIndex;
        set
        {
            if (!Set(ref _selectedTabIndex, value)) return;
            if (value == ChatTabIndex) _ = MarkChatReadAsync();
        }
    }

    private int _selectedTabIndex;

    /// <summary>
    /// Where Chat sits in the tab strip. A number, because WPF hands the window an index; the test in
    /// DashboardBindingsTests reads the window and fails if the strip is reordered without this moving with it.
    /// </summary>
    public const int ChatTabIndex = 6;

    private string _selectedThread = Bridge.Core.Data.ChatStore.DefaultThread;

    /// <summary>
    /// The conversation on screen. A thread is a room, and a message posted while looking at one belongs in it - so
    /// the selection is the address a post carries, not a filter applied afterwards.
    ///
    /// An empty value is ignored rather than turned into the main thread: the list is rebuilt on every refresh, and a
    /// rebuilt ListBox briefly reports no selection. Treating that as "the owner chose main" would move him out of the
    /// thread he was reading every few seconds.
    /// </summary>
    public string SelectedThread
    {
        get => _selectedThread;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == _selectedThread) return;
            if (!Set(ref _selectedThread, value)) return;
            _ = RefreshChatAsync();
        }
    }

    public RelayCommand SendChatCommand { get; private set; } = null!;

    private string _browserState = "not read yet";
    private string _browserHint = "";
    private string _browserFolder = "-";

    /// <summary>Connected, or the sentence that says what is missing.</summary>
    public string BrowserState { get => _browserState; private set => Set(ref _browserState, value); }

    /// <summary>The one step, in the owner's words, when nothing is attached.</summary>
    public string BrowserHint { get => _browserHint; private set => Set(ref _browserHint, value); }

    /// <summary>The folder to pick in "Load unpacked".</summary>
    public string BrowserFolder { get => _browserFolder; private set => Set(ref _browserFolder, value); }

    private sealed record BrowserPaths(string? ExtensionPath, bool Installed);

    private BrowserPaths? _browserPaths;

    /// <summary>Turns the two facts into the sentence the card shows.</summary>
    private void ApplyBrowser(bool connected, string[] extensions)
    {
        var path = _browserPaths?.ExtensionPath;
        if (connected)
        {
            BrowserState = "connected";
            BrowserFolder = path ?? "-";
            BrowserHint = "Extension " + string.Join(", ", extensions)
                + ". The agent can open tabs, read pages, click and type, and every call lands in the log.";
        }
        else if (_browserPaths is { Installed: false })
        {
            // Not "not connected": there is nothing to connect yet. Said as the folder it looked in, so a
            // build run from a development directory reads as that rather than as a broken install.
            BrowserState = "no extension folder";
            BrowserFolder = path ?? "-";
            BrowserHint = "There is no browser-extension folder next to the bridge, so there is nothing for a "
                + "browser to load. A normal install puts it there; a development build copies it there.";
        }
        else
        {
            BrowserState = "not connected";
            BrowserFolder = path ?? "-";
            BrowserHint = "In Chrome or Edge: open chrome://extensions, turn on Developer mode, press "
                + "\"Load unpacked\" and pick the folder above. Once per browser; it stays after that.";
        }
    }

    // --- The administrator switch, as a control rather than a promise ---

    private bool _elevationEnabled;
    private bool _elevationLoading;

    /// <summary>
    /// On means the bridge may ask Windows for administrator rights; off means every tool that needs them
    /// is refused with that reason. The setter posts the change, except while a refresh is writing the
    /// value the host already has, which is how a toggle that reads its own state avoids fighting itself.
    /// </summary>
    public bool ElevationEnabled
    {
        get => _elevationEnabled;
        set
        {
            if (!Set(ref _elevationEnabled, value)) return;
            Raise(nameof(ElevationText));
            if (!_elevationLoading) _ = SetElevationAsync(value);
        }
    }

    public string ElevationText => ElevationEnabled
        ? "Allowed. A tool that needs administrator rights may ask for them, and Windows still shows its own prompt before anything runs elevated."
        : "Off. Every tool that needs administrator rights is refused, and the refusal is recorded with its reason.";

    private string _elevationGoverned = "-";
    public string ElevationGoverned { get => _elevationGoverned; private set => Set(ref _elevationGoverned, value); }

    private string _elevationLast = "never";
    public string ElevationLast { get => _elevationLast; private set => Set(ref _elevationLast, value); }

    // --- The confirmation gate ---

    private bool _confirmationsEnabled = true;
    private bool _confirmationsLoading;

    public bool ConfirmationsEnabled
    {
        get => _confirmationsEnabled;
        set
        {
            if (!Set(ref _confirmationsEnabled, value)) return;
            Raise(nameof(ConfirmationText));
            if (!_confirmationsLoading) _ = SetConfirmationSwitchAsync(value);
        }
    }

    public string ConfirmationText => ConfirmationsEnabled
        ? "A delete, a file write or a settings change is refused the first time and waits here for you. The call runs only after you approve this exact request; approving one file does not approve another."
        : "Off. Deletes, file writes and settings changes run without asking. They are still recorded in the execution log.";

    private string _waitingHint = "Nothing is waiting for you.";
    public string WaitingHint { get => _waitingHint; private set => Set(ref _waitingHint, value); }

    private string _transfersHint = "";
    public string TransfersHint { get => _transfersHint; private set => Set(ref _transfersHint, value); }

    private string _omniFingerprint = "-";
    public string OmniFingerprint { get => _omniFingerprint; private set => Set(ref _omniFingerprint, value); }

    private string _omniAddress = "-";
    public string OmniAddress { get => _omniAddress; private set => Set(ref _omniAddress, value); }

    private string _omniHint = "The phone pairs to this machine by the fingerprint above.";
    public string OmniHint { get => _omniHint; private set => Set(ref _omniHint, value); }
    private string _auditStatus = "The journal has not been checked yet.";
    public string AuditStatus { get => _auditStatus; private set => Set(ref _auditStatus, value); }

    private string _adminTokenHint = "The local admin token is a credential for this machine's API. Rotating it "
        + "keeps this window working: the previous value stays valid for five minutes.";
    public string AdminTokenHint { get => _adminTokenHint; private set => Set(ref _adminTokenHint, value); }

    private string _omniPeerHint = "";
    public string OmniPeerHint { get => _omniPeerHint; private set => Set(ref _omniPeerHint, value); }

    // --- The read-only page a phone can open. Off unless the owner turned it on. ---

    private string _mobileState = "not checked";
    public string MobileState { get => _mobileState; private set => Set(ref _mobileState, value); }

    private string _mobileLink = "-";
    public string MobileLink { get => _mobileLink; private set => Set(ref _mobileLink, value); }

    /// <summary>The phones that may open the page. One row per phone, each with its own Revoke: cutting off
    /// the one he does not recognise must not log out the one in his hand.</summary>
    public ObservableCollection<MobileSessionRow> MobileSessions { get; } = new();

    /// <summary>
    /// What the bridge is running, in one card. Every row comes from Bridge.Core.Runtime.ControlSurface, so the
    /// sentences are tested there and the window only shows them.
    /// </summary>
    public ObservableCollection<Bridge.Core.Runtime.ControlRow> ControlRows { get; } = new();

    /// <summary>Whether the phone page is on, as the host last said. The control card needs a yes or no, not a sentence.</summary>
    public bool MobilePageOn { get => _mobilePageOn; private set => Set(ref _mobilePageOn, value); }

    private bool _mobilePageOn;

    /// <summary>Tool groups, each with the switch that turns all of its tools off at once.</summary>
    public ObservableCollection<ToolGroupRow> ToolGroups { get; } = new();

    private string _toolGroupHint = "";
    public string ToolGroupHint { get => _toolGroupHint; private set => Set(ref _toolGroupHint, value); }

    /// <summary>Peer keys that asked to connect and are waiting for the owner's answer.</summary>
    public ObservableCollection<OmniPendingPeerRow> OmniPendingPeers { get; } = new();

    /// <summary>Keys this machine already trusts. Each row can end that peer's live session without
    /// un-pairing it: "stop now" and "never again" are different answers.</summary>
    public ObservableCollection<OmniPinnedPeerRow> OmniPinnedPeers { get; } = new();

    private string _omniSessionHint = "";
    public string OmniSessionHint { get => _omniSessionHint; private set => Set(ref _omniSessionHint, value); }

    /// <summary>What the phone may start. Written here, on the machine, and nowhere else.</summary>
    public ObservableCollection<SavedTaskRow> SavedTasks { get; } = new();

    private string _mobileHint = "";
    public string MobileHint { get => _mobileHint; private set => Set(ref _mobileHint, value); }

    private string _endpoint = "-";
    public string Endpoint { get => _endpoint; private set => Set(ref _endpoint, value); }

    private string _deviceName = "-";
    public string DeviceName { get => _deviceName; private set => Set(ref _deviceName, value); }

    private string _deviceOs = "-";
    public string DeviceOs { get => _deviceOs; private set => Set(ref _deviceOs, value); }

    private string _deviceUser = "-";
    public string DeviceUser { get => _deviceUser; private set => Set(ref _deviceUser, value); }

    private string _profile = "-";
    public string Profile { get => _profile; private set => Set(ref _profile, value); }

    private string _uptime = "-";
    public string Uptime { get => _uptime; private set => Set(ref _uptime, value); }

    private string _toolsTotal = "0";
    public string ToolsTotal { get => _toolsTotal; private set => Set(ref _toolsTotal, value); }

    private string _tasksRunning = "0";
    public string TasksRunning { get => _tasksRunning; private set => Set(ref _tasksRunning, value); }

    private string _tasksPending = "0";
    public string TasksPending { get => _tasksPending; private set => Set(ref _tasksPending, value); }

    private string _connectionsActive = "0";
    public string ConnectionsActive { get => _connectionsActive; private set => Set(ref _connectionsActive, value); }

    private string _lastAudit = "-";
    public string LastAudit { get => _lastAudit; private set => Set(ref _lastAudit, value); }

    private bool _hasRecordedAnything;
    /// <summary>True once the bridge has recorded any tool call at all, which is what ends the first run.</summary>
    public bool HasRecordedAnything
    {
        get => _hasRecordedAnything;
        private set { if (Set(ref _hasRecordedAnything, value)) Raise(nameof(IsFirstRun)); }
    }

    /// <summary>
    /// True on an install that has never done anything: nothing in the journal, so nothing has been asked of it
    /// yet. The first-run card is the only thing that shows in that state, and it disappears for good after the
    /// first tool call rather than after the first refresh.
    /// </summary>
    public bool IsFirstRun => Bridge.Core.Runtime.FirstRun.IsFresh(_hasRecordedAnything);

    /// <summary>
    /// True when nothing has called this bridge yet. The Connections tab says so in a sentence instead of showing a
    /// bare header row over an empty grid, which reads as a broken table rather than as a quiet machine.
    /// </summary>
    public bool NoConnections => Connections.Count == 0;

    private string _classification = "-";
    public string Classification { get => _classification; private set => Set(ref _classification, value); }

    private string _publicIp = "-";
    public string PublicIp { get => _publicIp; private set => Set(ref _publicIp, value); }

    private string _gateway = "-";
    public string Gateway { get => _gateway; private set => Set(ref _gateway, value); }

    private string _httpsText = "-";
    public string HttpsText { get => _httpsText; private set => Set(ref _httpsText, value); }

    private string _oauthText = "-";
    public string OauthText { get => _oauthText; private set => Set(ref _oauthText, value); }

    private string _reachability = "-";
    public string Reachability { get => _reachability; private set => Set(ref _reachability, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set => Set(ref _errorText, value); }

    private string _pairingCode = "-";
    public string PairingCode { get => _pairingCode; private set => Set(ref _pairingCode, value); }

    private string _pairingExpiry = "Press the button to issue a one-time code.";
    public string PairingExpiry { get => _pairingExpiry; private set => Set(ref _pairingExpiry, value); }

    // The same code as a picture, so pairing does not depend on typing eight characters off a screen. It
    // is drawn on this machine; the code travels in the link's fragment, which no server ever receives.
    private System.Windows.Media.ImageSource? _pairingQr;
    public System.Windows.Media.ImageSource? PairingQr
    {
        get => _pairingQr;
        private set { Set(ref _pairingQr, value); Raise(nameof(HasPairingQr)); }
    }
    public bool HasPairingQr => _pairingQr is not null;

    private string _pairingQrHint = "Scan this with a phone camera to pair without typing anything.";
    public string PairingQrHint { get => _pairingQrHint; private set => Set(ref _pairingQrHint, value); }

    // The code the QR carries is the mobile one, minted by "New code" and redeemed by the phone page. The
    // client pairing code above is a different code with a different store behind it: a QR that carried
    // that one would scan cleanly and then be refused by the page it opened.
    private string _mobilePairingCode = "";
    public string MobilePairingCode { get => _mobilePairingCode; private set => Set(ref _mobilePairingCode, value); }

    // ---- internet exposure ----
    // The dashboard owns the tunnel: it is the only place it can be switched on, and while it is on the
    // window says so in words, in colour, and with the address that is actually reachable.

    private bool _tunnelRunning;
    public bool TunnelRunning
    {
        get => _tunnelRunning;
        private set
        {
            if (!Set(ref _tunnelRunning, value)) return;
            Raise(nameof(TunnelStateText));
            Raise(nameof(TunnelStateBrush));
            Raise(nameof(TunnelToggleText));
            Raise(nameof(TunnelBannerText));
            Raise(nameof(CanToggleTunnel));
        }
    }

    // The ngrok agent is not bundled with the installer, so on a fresh install this is false and the tab
    // has to offer the download next to the connect button rather than only naming it further down.
    /// <summary>Whether the address the tunnel reported has answered the bridge's own probe. Set by every poll
    /// from the bridge's answer; false until something proves otherwise.</summary>
    private bool _tunnelAnswering = true;
    public bool TunnelAnswering
    {
        get => _tunnelAnswering;
        private set
        {
            if (!Set(ref _tunnelAnswering, value)) return;
            Raise(nameof(TunnelStateText));
            Raise(nameof(TunnelBannerText));
        }
    }

    private bool _tunnelClientFound = true;
    public bool TunnelClientFound
    {
        get => _tunnelClientFound;
        private set
        {
            if (!Set(ref _tunnelClientFound, value)) return;
            Raise(nameof(TunnelAgentMissing));
            Raise(nameof(CanToggleTunnel));
        }
    }

    public bool TunnelAgentMissing => !TunnelClientFound;

    /// <summary>
    /// A record of whether this machine has ever been exposed, kept for the status line. It starts nothing:
    /// the host does not reopen the tunnel at boot whatever this says, so there is no switch for it on the
    /// window. A public address that returns with nobody at the keyboard is the failure this product can
    /// least afford.
    /// </summary>
    private bool _tunnelAutoConnect;
    public bool TunnelAutoConnect
    {
        get => _tunnelAutoConnect;
        set
        {
            if (!Set(ref _tunnelAutoConnect, value)) return;
            Raise(nameof(TunnelAutoConnectText));
            _ = SetAutoConnectAsync(value);
        }
    }

    public string TunnelAutoConnectText => TunnelAutoConnect
        ? "This machine has been exposed before. It is not reopened at startup: pressing Connect is the only thing that opens it."
        : "This machine has not been exposed. Pressing Connect is the only thing that opens it.";

    private async Task SetAutoConnectAsync(bool enabled)
    {
        var result = await _api.SetAutoConnectAsync(enabled);
        if (result is null)
        {
            ErrorText = "Could not change the reconnect setting: " + (_api.LastError ?? "no answer from the bridge");
            return;
        }
        // The bridge is the source of truth: if it disagrees with what was clicked, show its answer.
        if (result.AutoConnect != enabled)
        {
            _tunnelAutoConnect = result.AutoConnect;
            Raise(nameof(TunnelAutoConnect));
            Raise(nameof(TunnelAutoConnectText));
        }
    }

    /// <summary>Whether the bridge starts itself when the owner signs in. It launches the host and
    /// nothing else: the tunnel keeps its own flag, so this never exposes the machine by itself.</summary>
    private bool _startWithWindows;
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!Set(ref _startWithWindows, value)) return;
            Raise(nameof(StartWithWindowsText));
            _ = SetStartWithWindowsAsync(value);
        }
    }

    public string StartWithWindowsText => StartWithWindows
        ? "Start with Windows: ON. The bridge starts when you sign in, so it is already running when you come back to the machine."
        : "Start with Windows: OFF. After a restart the bridge does not start until you open it.";

    private async Task SetStartWithWindowsAsync(bool enabled)
    {
        var result = await _api.SetStartupAsync(enabled);
        if (result is null)
        {
            ErrorText = "Could not change the start-up setting: " + (_api.LastError ?? "no answer from the bridge");
            return;
        }
        // The bridge is the source of truth: a Run value that could not be written must not show as ticked.
        if (result.Enabled != enabled)
        {
            _startWithWindows = result.Enabled;
            Raise(nameof(StartWithWindows));
            Raise(nameof(StartWithWindowsText));
        }
    }

    private string _tunnelAgentPath = "";
    public string TunnelAgentPath
    {
        get => _tunnelAgentPath;
        private set
        {
            if (!Set(ref _tunnelAgentPath, value)) return;
            Raise(nameof(TunnelAgentInstalledText));
        }
    }

    /// <summary>Shown instead of the "press the button to download it" paragraph once the agent is
    /// there, so the card never tells the user to fetch something they already have.</summary>
    public string TunnelAgentInstalledText => Bridge.Core.TunnelAgentCopy.Installed(TunnelAgentPath);

    /// <summary>Connecting cannot work without the agent, so the button is disabled rather than left to
    /// fail on press. Disconnecting always stays available.</summary>
    public bool CanToggleTunnel => TunnelRunning || TunnelClientFound;

    // Three states, not two. "Running" is a process; "reachable" is an address that answers. The screen used to
    // say REACHABLE as soon as the agent process existed, and an agent that had failed to open a session still
    // printed a URL - ngrok's own signup page - so the tab told the owner the opposite of the truth.
    public string TunnelStateText => !TunnelRunning
        ? "LOCAL ONLY"
        : TunnelAnswering ? "REACHABLE FROM THE INTERNET" : "TUNNEL UP, ADDRESS NOT ANSWERING";
    public System.Windows.Media.Brush TunnelStateBrush => Bridge.Dashboard.Theme.ThemeBrushes.Get(TunnelRunning ? "BadRed" : "OkGreen");
    public string TunnelToggleText => TunnelRunning ? "Disconnect from the internet" : "Connect to the internet";
    public string TunnelBannerText => !TunnelRunning
        ? ""
        : TunnelAnswering
            ? "This machine is reachable from the internet right now at " + TunnelUrl + " - anyone with a valid token can reach it. Press \"Disconnect from the internet\" to close it."
            : "The tunnel client is running, but the address it reported is not answering this bridge, so this machine may not be reachable at all. Do not hand out the address above. Press \"Disconnect from the internet\", then Connect again.";

    private string _tunnelUrl = "-";
    public string TunnelUrl
    {
        get => _tunnelUrl;
        private set { if (Set(ref _tunnelUrl, value)) Raise(nameof(TunnelBannerText)); }
    }

    /// <summary>The paste field. The value is handed to the bridge and cleared from the box; it is
    /// never read back, so there is nothing to display afterwards.</summary>
    private string _tunnelTokenInput = "";
    public string TunnelTokenInput { get => _tunnelTokenInput; set => Set(ref _tunnelTokenInput, value); }

    private bool _tunnelTokenConfigured;
    public bool TunnelTokenConfigured
    {
        get => _tunnelTokenConfigured;
        private set
        {
            if (!Set(ref _tunnelTokenConfigured, value)) return;
            Raise(nameof(TunnelTokenStatus));
        }
    }

    public string TunnelTokenStatus => TunnelTokenConfigured
        ? "A token is configured and stored encrypted. The value is never shown again."
        : "No token configured. Paste your ngrok authtoken below once.";

    /// <summary>The reserved domain. Unlike the authtoken this is not a secret and the bridge reads it
    /// back, so the box shows what is actually configured instead of an empty field.</summary>
    private string _tunnelHostnameInput = "";
    private string _tunnelHostnameConfiguredValue = "";
    private bool _tunnelHostnameDirty;

    public string TunnelHostnameInput
    {
        get => _tunnelHostnameInput;
        set
        {
            if (!Set(ref _tunnelHostnameInput, value)) return;
            if (!string.Equals((value ?? "").Trim(), _tunnelHostnameConfiguredValue, StringComparison.Ordinal))
                _tunnelHostnameDirty = true;
        }
    }

    private string _tunnelHostnameStatus = "No reserved domain: ngrok assigns a new address on each start.";
    public string TunnelHostnameStatus { get => _tunnelHostnameStatus; private set => Set(ref _tunnelHostnameStatus, value); }

    private bool _tunnelHostnameConfigured;
    public bool TunnelHostnameConfigured { get => _tunnelHostnameConfigured; private set => Set(ref _tunnelHostnameConfigured, value); }

    private string _tunnelProvider = "-";
    public string TunnelProvider { get => _tunnelProvider; private set => Set(ref _tunnelProvider, value); }

    private string _tunnelAgentStatus = "";
    public string TunnelAgentStatus { get => _tunnelAgentStatus; private set => Set(ref _tunnelAgentStatus, value); }

    private string _tunnelThumbprint = "-";
    public string TunnelThumbprint { get => _tunnelThumbprint; private set => Set(ref _tunnelThumbprint, value); }

    private string _tunnelDetail = "Checking the tunnel state...";
    public string TunnelDetail { get => _tunnelDetail; private set => Set(ref _tunnelDetail, value); }

    private bool _tunnelBusy;

    private async Task ToggleTunnelAsync()
    {
        if (_tunnelBusy) return;
        _tunnelBusy = true;
        TunnelDetail = TunnelRunning ? "Closing the tunnel and confirming the address is gone..." : "Starting the tunnel client...";
        try
        {
            if (TunnelRunning)
            {
                var stopped = await _api.StopTunnelAsync();
                if (stopped is null)
                {
                    TunnelDetail = "The stop request failed: " + (_api.LastError ?? "no answer from the bridge");
                }
                else if (!stopped.Ok)
                {
                    // Never dress a failed kill switch as success. With a reserved domain the hostname
                    // does not disappear, so an answer usually means another session holds it.
                    TunnelDetail = "STOP NOT CONFIRMED: the address still answers. Check for another ngrok session " +
                                   "on this account, and treat this machine as exposed until it stops answering. " +
                                   "(" + (stopped.Error ?? "no detail") + ")";
                }
                else
                {
                    TunnelDetail = "Tunnel closed. The public address no longer answers; the bridge is local again.";
                }
            }
            else
            {
                var started = await _api.StartTunnelAsync();
                TunnelDetail = started is { Ok: true }
                    ? "Tunnel is up at " + started.PublicUrl + ". Turn it off when you are done."
                    : "The tunnel did not start: " + (started?.Error ?? _api.LastError ?? "no answer from the bridge");
            }
        }
        finally
        {
            _tunnelBusy = false;

            await RefreshTunnelAsync();
        }
    }

    private async Task RotateAdminTokenAsync()
    {
        var result = await _api.RotateAdminTokenAsync();
        if (result is null || result.Rotated != true)
        {
            AdminTokenHint = "The token was not rotated: " + (_api.LastError ?? "no answer") + ".";
            return;
        }
        // The dashboard reads the file per request, so the next call already uses the new value; the old one
        // stays answerable for the overlap the host reports.
        AdminTokenHint = "A new admin token was written. The previous one stays valid for "
            + (result.OverlapMinutes?.ToString() ?? "5") + " more minutes, so nothing was logged out.";
    }


    /// <summary>A timestamp a person can read, or the raw value when it is not one.</summary>
    private static string FriendlyTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return DateTimeOffset.TryParse(value, out var when)
            ? when.ToLocalTime().ToString("dd MMM HH:mm")
            : value!;
    }

    private async Task SetToolGroupAsync(ToolGroupRow row, bool allowed)
    {
        var result = await _api.SetGroupAsync(row.Name, allowed);
        if (result is null || !string.IsNullOrWhiteSpace(result.Error))
        {
            ErrorText = "The " + row.Name + " group was not changed: "
                + (result?.Error ?? _api.LastError ?? "no answer") + ".";
        }
        else
        {
            ErrorText = "";
            ToolGroupHint = "The " + row.Name + " group is now " + (allowed ? "on" : "off")
                + ". It is written in the journal.";
        }
        await RefreshAsync();
    }

    private async Task SaveTunnelTokenAsync()
    {
        var token = (TunnelTokenInput ?? "").Trim();
        if (token.Length == 0)
        {
            TunnelAgentStatus = "Paste the authtoken first.";
            return;
        }

        var result = await _api.SetTunnelTokenAsync(token);
        // Clear the box either way: the value lives in the bridge now, not in this window.
        TunnelTokenInput = "";
        if (result is null || !result.Configured)
        {
            TunnelAgentStatus = "The token was not stored: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        TunnelTokenConfigured = true;
        TunnelAgentStatus = "Token stored. Press Connect to the internet when you are ready.";
    }

    private async Task ClearTunnelTokenAsync()
    {
        var result = await _api.ClearTunnelTokenAsync();
        if (result is null)
        {
            TunnelAgentStatus = "Could not clear the token: " + (_api.LastError ?? "no answer from the bridge");
            return;
        }
        TunnelTokenConfigured = result.Configured;
        TunnelAgentStatus = "Token cleared. Nothing on this machine can start the tunnel until a new one is pasted.";
    }

    private async Task SaveTunnelHostnameAsync()
    {
        var hostname = (TunnelHostnameInput ?? "").Trim();
        if (hostname.Length == 0)
        {
            TunnelHostnameStatus = "Enter the domain first, for example your-name.ngrok-free.dev.";
            return;
        }

        var result = await _api.SetTunnelHostnameAsync(hostname);
        if (result is null || !result.Configured)
        {
            TunnelHostnameStatus = "The domain was not saved: " + (result?.Error ?? _api.LastError ?? "the bridge did not answer");
            return;
        }

        _tunnelHostnameDirty = false;
        await RefreshTunnelAsync();
        TunnelHostnameInput = result.Hostname ?? hostname;
        TunnelHostnameStatus = "Saved: the next connect asks for " + (result.Hostname ?? hostname) + ". Reconnect to publish it.";
    }

    private async Task ClearTunnelHostnameAsync()
    {
        var result = await _api.ClearTunnelHostnameAsync();
        if (result is null)
        {
            TunnelHostnameStatus = "Could not clear the domain: " + (_api.LastError ?? "no answer from the bridge");
            return;
        }

        _tunnelHostnameDirty = false;
        await RefreshTunnelAsync();
        TunnelHostnameInput = "";
        TunnelHostnameStatus = "Cleared. The next connect uses a new ngrok address.";
    }

    private async Task DownloadTunnelAgentAsync()
    {
        TunnelAgentStatus = "Downloading the ngrok agent and checking its SHA-256...";
        var result = await _api.DownloadTunnelAgentAsync();
        TunnelAgentStatus = result is { Ok: true }
            ? "The ngrok agent was downloaded, verified against ngrok's published hash, and installed."
            : "The agent was not installed: " + (result?.Error ?? _api.LastError ?? "no answer from the bridge");
        await RefreshTunnelAsync();
    }

    private async Task RefreshTunnelAsync()
    {
        var tunnel = await _api.GetTunnelAsync();
        if (tunnel is null)
        {
            TunnelDetail = "Tunnel state unknown: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        TunnelRunning = tunnel.Running;
        TunnelClientFound = tunnel.ClientFound;
        TunnelAgentPath = tunnel.AgentPath ?? "";
        _tunnelAutoConnect = tunnel.AutoConnect;
        Raise(nameof(TunnelAutoConnect));
        Raise(nameof(TunnelAutoConnectText));
        var startup = await _api.GetStartupAsync();
        if (startup is not null)
        {
            _startWithWindows = startup.Enabled;
            Raise(nameof(StartWithWindows));
            Raise(nameof(StartWithWindowsText));
        }
        TunnelOrigin = !string.IsNullOrWhiteSpace(tunnel.PublicUrl) ? tunnel.PublicUrl!.TrimEnd('/')
            : !string.IsNullOrWhiteSpace(tunnel.ConfiguredHostname) ? "https://" + tunnel.ConfiguredHostname.TrimEnd('/')
            : !string.IsNullOrWhiteSpace(tunnel.LastKnownAddress) ? tunnel.LastKnownAddress!.TrimEnd('/')
            : "";
        TunnelTokenConfigured = tunnel.TokenConfigured;
        // The QR carries the address as well as the code: a new public address means a new picture.
        RefreshPairingQr();
        // The reserved domain is shown from the bridge, but never over a value the owner is in the
        // middle of typing: that would eat the edit on the next refresh tick.
        _tunnelHostnameConfiguredValue = (tunnel.ConfiguredHostname ?? "").Trim();
        TunnelHostnameConfigured = _tunnelHostnameConfiguredValue.Length > 0;
        if (!_tunnelHostnameDirty) TunnelHostnameInput = _tunnelHostnameConfiguredValue;
        TunnelHostnameStatus = _tunnelHostnameConfiguredValue.Length > 0
            ? "Reserved domain: " + _tunnelHostnameConfiguredValue + ". This is the address the next connect asks for."
            : "No reserved domain: ngrok assigns a new address on each start.";
        TunnelProvider = string.IsNullOrWhiteSpace(tunnel.Provider) ? "-" : tunnel.Provider!;
        // PublicUrl only exists while the tunnel is up. When it is down the tab must still name the
        // address the user is about to publish, so each case assigns and the last one does not overwrite
        // the others: the fixed hostname first, then the address the tunnel last actually had.
        if (!string.IsNullOrWhiteSpace(tunnel.PublicUrl))
            TunnelUrl = tunnel.PublicUrl!;
        else if (!string.IsNullOrWhiteSpace(tunnel.ConfiguredHostname))
            TunnelUrl = "https://" + tunnel.ConfiguredHostname + "  (this account's fixed address - published when you connect)";
        else if (!string.IsNullOrWhiteSpace(tunnel.LastKnownAddress))
            TunnelUrl = tunnel.LastKnownAddress! + "  (last known - press Connect to publish it again)";
        else
            // Nothing reserved and nothing remembered: say what the address will be, because a dash
            // tells the reader nothing and this tab exists to say what is about to be published.
            TunnelUrl = "ngrok-free.dev, assigned on each start";
        TunnelThumbprint = string.IsNullOrWhiteSpace(tunnel.CertificateThumbprint)
            ? "not available (HTTPS is off)"
            : tunnel.CertificateThumbprint!;
        TunnelAnswering = !tunnel.Running || tunnel.AddressAnswering;
        if (!string.IsNullOrWhiteSpace(tunnel.LastError)) TunnelDetail = tunnel.LastError!;
        else if (tunnel.Running) TunnelDetail = "Up since " + ShortTime(tunnel.StartedAt) + "."
            + (tunnel.CrashGuardActive ? "" : "  WARNING: the tunnel client could not be placed in a kill-on-close job, so a crash of the bridge would leave it running. Disconnect before closing the bridge by any other means.")
            + (tunnel.AddressAnswering ? "" : "  WARNING: the public address stopped answering; the tunnel may have dropped. Disconnect and connect again.");
        else if (!tunnel.ClientFound) TunnelDetail = "The ngrok agent was not found. Press \"Get the ngrok agent\", or install it from ngrok.com/download.";
        else TunnelDetail = "Off. The bridge answers on this machine only.";
    }

    private string _selectedProfile = "";
    public string SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!Set(ref _selectedProfile, value)) return;
            if (!_loadingProfile && !string.IsNullOrWhiteSpace(value)) _ = ChangeProfileAsync(value);
        }
    }

    public string DataDirectory { get; }
    public string RootUrl => _api.RootUrl;

    /// <summary>Shown while the dashboard is waiting for the host, and if the host never arrives.</summary>
    public void ReportStartupProgress(string text) => ErrorText = text;

    public void ReportStartupFailure(string text)
    {
        IsOnline = false;
        ErrorText = text;
    }
    public string EndpointHint { get; }

    /// <summary>
    /// The conversation, refreshed with the other lists. It is replaced rather than appended to, because the
    /// bridge is the record: a message posted from the command line or by an agent has to appear here too, and a
    /// list the window keeps in its own head would be a second record that disagrees.
    /// </summary>
    private async Task RefreshChatAsync()
    {
        try
        {
            var chat = await _api.GetChatAsync(SelectedThread);
            if (chat is null)
            {
                ChatHint = "This bridge build has no chat route.";
                return;
            }

            // The list of rooms first, and only rebuilt when it actually changed - a collection that is cleared and
            // refilled on every tick is a list that steals the click somebody was making.
            var threads = chat.Threads.Select(t => new ChatThreadRow(t)).ToList();
            // An empty store still has the main thread - that is where anything without a room goes - so the list
            // shows it rather than an empty panel that looks like the feature is missing.
            if (threads.Count == 0) threads.Add(new ChatThreadRow(Bridge.Core.Data.ChatStore.DefaultThread));
            var sameThreads = threads.Count == ChatThreads.Count
                && threads.Select(t => (t.Thread, t.Messages, t.When))
                    .SequenceEqual(ChatThreads.Select(t => (t.Thread, t.Messages, t.When)));
            if (!sameThreads)
            {
                ChatThreads.Clear();
                foreach (var thread in threads) ChatThreads.Add(thread);
            }

            var rows = chat.Messages.Select(m => new ChatRow(m, OpenAttachmentAsync)).ToList();
            var same = rows.Count == Chat.Count && rows.Select(r => r.Id).SequenceEqual(Chat.Select(r => r.Id));
            if (!same)
            {
                Chat.Clear();
                foreach (var row in rows) Chat.Add(row);
            }
            ChatUnread = chat.Unread;
            // Reading the conversation counts as reading it: a count that only clears when you leave and come back
            // would be a count that lies while you are looking at the messages.
            if (SelectedTabIndex == ChatTabIndex && chat.Unread > 0) await MarkChatReadAsync();

            ChatHint = rows.Count == 0
                ? "Nothing in " + SelectedThread + " yet. Say something and the agent reads it the next time it looks."
                : "In " + SelectedThread + ". The agent reads this the next time it looks. " + rows.Count
                  + (rows.Count == 1 ? " message." : " messages.");
        }
        catch (Exception error)
        {
            ChatHint = "The conversation could not be read: " + error.Message;
        }
    }

    /// <summary>
    /// Sends what is in the box. The box is cleared at once and the text moves to the outbox, because the one thing
    /// this must never do is lose what somebody typed: a message that fails stays on screen with its reason and a
    /// Retry, and the composer is free for the next one.
    /// </summary>
    private Task SendChatAsync()
    {
        var text = (ChatText ?? "").Trim();
        if (text.Length == 0)
        {
            ChatHint = "There is nothing to send.";
            return Task.CompletedTask;
        }
        ChatText = "";
        var file = ChatAttachPath;
        ClearAttachment();
        Outbox.Enqueue(text, SelectedThread, string.IsNullOrWhiteSpace(file) ? null : file);
        ChatHint = "Sending to " + SelectedThread + "...";
        return Task.CompletedTask;
    }

    /// <summary>
    /// Picks a file for the next message. The same refusals the bridge applies are applied here first, so the reason
    /// appears beside the composer instead of the message failing after it is sent.
    /// </summary>
    private void PickAttachment()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Send a file with the message",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;

        var refusal = Bridge.Core.Data.ChatAttachments.Refusal(dialog.FileName);
        if (refusal.Length > 0)
        {
            ChatAttachLabel = refusal;
            ChatAttachPath = "";
            return;
        }
        ChatAttachPath = dialog.FileName;
        ChatAttachLabel = Path.GetFileName(dialog.FileName) + " will go with the next message.";
    }

    private void ClearAttachment()
    {
        ChatAttachPath = "";
        ChatAttachLabel = "";
    }

    /// <summary>
    /// Opens an attachment: the bytes come from the bridge's own route, land in a temporary file, and are handed to
    /// whatever the desktop opens that type with. The bridge never runs anything - the person double-clicks.
    /// </summary>
    private async Task OpenAttachmentAsync(string id)
    {
        try
        {
            var path = await _api.SaveChatAttachmentAsync(id);
            if (string.IsNullOrWhiteSpace(path))
            {
                ChatHint = "That attachment is no longer in the bridge.";
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            ChatHint = "The attachment could not be opened: " + error.Message;
        }
    }

    /// <summary>Tells the bridge the conversation on screen has been read, and clears the count here at once.</summary>
    private async Task MarkChatReadAsync()
    {
        try
        {
            await _api.MarkChatReadAsync(SelectedThread);
            ChatUnread = 0;
        }
        catch (Exception)
        {
            // A read receipt that does not go is not worth a sentence on screen: the count stays, which is the
            // truthful thing for it to do.
        }
    }

    /// <summary>
    /// Rebuilds the control card from the state the window has just read. Only when something changed: a list that is
    /// cleared and refilled on every tick is a list that flickers while somebody is reading it.
    /// </summary>
    private void ApplyControlRows()
    {
        var sessions = MobileSessions.Count(session => session.Id.Length > 0);
        var snapshot = new Bridge.Core.Runtime.ControlSnapshot(
            Online: IsOnline,
            HostBesideWindow: CanStartBridge,
            TunnelUp: TunnelRunning,
            TunnelUrl: TunnelUrl,
            PhoneEnabled: MobilePageOn,
            PhoneSessions: sessions,
            PairedDevices: OmniPinnedPeers.Count);

        var rows = Bridge.Core.Runtime.ControlSurface.Rows(snapshot);
        var same = rows.Count == ControlRows.Count
            && rows.Select(row => (row.Label, row.Value, row.Detail))
                .SequenceEqual(ControlRows.Select(row => (row.Label, row.Value, row.Detail)));
        if (same) return;
        ControlRows.Clear();
        foreach (var row in rows) ControlRows.Add(row);
    }

    /// <summary>One attempt at one queued message. The outbox owns the state; this only knows how to talk to the API.</summary>
    private async Task SendQueuedAsync(Bridge.Core.Data.ChatSend item)
    {
        try
        {
            var posted = await _api.PostChatAsync(item.Text, item.Thread, item.File);
            if (posted is null)
            {
                Outbox.Fail(item, "the bridge did not accept it");
                ChatHint = "The bridge did not accept the message. Retry, or check that it is running.";
                return;
            }
            Outbox.Settle(item);
            await RefreshChatAsync();
        }
        catch (Exception error)
        {
            Outbox.Fail(item, error.Message);
            ChatHint = "The message did not go. It is still on screen: press Retry.";
        }
    }

    /// <summary>
    /// Starts the host this build shipped with, then tries the admin API again. The reconnect is a retry loop
    /// rather than a single call: a host that has just been started needs a moment before it answers, and a
    /// window that gave up after one attempt would say "still offline" about a bridge that was already up.
    /// </summary>
    private async Task StartBridgeAsync()
    {
        var path = Bridge.Core.Runtime.BridgeLauncher.Resolve(AppContext.BaseDirectory);
        var result = Bridge.Core.Runtime.BridgeLauncher.Start(path, DataDirectory);
        LauncherMessage = result.Message;
        if (!result.Started) return;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(700);
            await RefreshAsync();
            if (IsOnline)
            {
                LauncherMessage = "The bridge is up. This window is reading it again.";
                return;
            }
        }
        LauncherMessage = "The bridge was started but has not answered yet. Press Refresh in a moment; "
            + "if it never answers, the log next to the data directory says why.";
    }

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var status = await _api.GetStatusAsync();
            if (status is null)
            {
                IsOnline = false;
                ErrorText = "Cannot reach the bridge admin API at " + EndpointHint
                    + (string.IsNullOrWhiteSpace(_api.LastError) ? "" : " - " + _api.LastError)
                    + (_api.LastState == Bridge.Dashboard.Services.BridgeReachability.Unauthorized
                        ? " Press Refresh once the host is running; the dashboard re-reads its token every time."
                        : "");
                return;
            }

            IsOnline = true;
            ErrorText = _api.LastError ?? "";
            Endpoint = status.McpEndpoint;
            HttpsText = status.HttpsEnabled ? "HTTPS" : "HTTP";
            OauthText = status.OAuthEnabled ? "OAuth 2.1 PKCE" : "Pairing only";
            Profile = status.ActiveProfile;
            ToolsTotal = status.ToolsTotal.ToString();
            TasksRunning = status.TasksRunning.ToString();
            TasksPending = status.TasksPending.ToString();
            ConnectionsActive = status.ConnectionsActive.ToString();
            LastAudit = ShortTime(status.LastAuditAt);
            // The first-run card is about the install, not about this minute: a restart is not a fresh install,
            // and a bridge that has ever recorded a tool call has been used.
            HasRecordedAnything = !string.IsNullOrWhiteSpace(status.LastAuditAt);
            Uptime = FormatUptime(status.UptimeSeconds);
            if (status.Device is { } d)
            {
                DeviceName = d.Name;
                DeviceOs = d.Os + " " + d.OsVersion + " (" + d.Architecture + ")";
                DeviceUser = d.UserName + (d.IsElevated ? "  [elevated]" : "");
            }
            if (status.Network is { } n)
            {
                Classification = n.Classification;
                PublicIp = n.PublicIPv4 ?? n.PublicIPv6 ?? "-";
                Gateway = n.Gateway ?? "-";
                Reachability = n.ReachabilityNote ?? "-";
            }

            var profileState = await _api.GetProfileAsync();
            if (profileState is not null)
            {
                _loadingProfile = true;
                try
                {
                    if (Profiles.Count == 0)
                        foreach (var name in profileState.Available) Profiles.Add(name);
                    if (!string.IsNullOrWhiteSpace(profileState.Active) && _selectedProfile != profileState.Active)
                    {
                        _selectedProfile = profileState.Active;
                        Raise(nameof(SelectedProfile));
                    }
                }
                finally { _loadingProfile = false; }
            }

            await RefreshTunnelAsync();
            await RefreshGateAsync();
            // Status, profile and tunnel refresh every tick; the four lists every fifth. Each refresh is
            // several admin calls, and a window that polls everything every 3 seconds is a small flood.
            _tick++;
            if (_tick == 1 || _tick % 5 == 0)
            {
                Replace(Connections, await _api.GetConnectionsAsync());
                Raise(nameof(NoConnections));
                // The client list changes when somebody pairs or when the owner revokes, not every fifteen seconds, and
                // every poll is an admin call the bridge has to rate-limit. Slower than the lists that move on their own.
                if (_tick % 15 == 0) await RefreshClientsAsync();
                Replace(Permissions, await _api.GetPermissionsAsync());
                Replace(Tasks, await _api.GetTasksAsync());
                Raise(nameof(NoTasks));
                await RefreshChatAsync();
                Replace(Log, await _api.GetLogAsync());
            }
            // Optional feature, so it is read last and it can never take the primary status down with it.
            // A dashboard that shows nothing because an optional endpoint misbehaved is worse than one that
            // shows the bridge and says OmniLink is not available.
            try
            {
                var omni = await _api.GetOmniAsync();
                if (omni is null)
                {
                    OmniState = "not available";
                    OmniFingerprint = "-";
                    OmniAddress = "-";
                    OmniHint = "This bridge build has no OmniLink endpoint.";
                }
                else if (string.Equals(omni.Status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    OmniState = "running";
                    OmniFingerprint = string.IsNullOrWhiteSpace(omni.Fingerprint) ? "-" : omni.Fingerprint!;
                    OmniAddress = "port " + (omni.Port?.ToString() ?? "?") + " (loopback until opened)";
                    OmniHint = "Type this fingerprint into the phone to pair it. Nothing is reachable off this "
                        + "machine until the listener is opened deliberately.";
                }
                else
                {
                    OmniState = omni.Status;
                    OmniFingerprint = "-";
                    OmniAddress = "-";
                    OmniHint = string.IsNullOrWhiteSpace(omni.Reason) ? "OmniLink is not running." : omni.Reason!;
                }

            }
            catch (Exception omniError)
            {
                OmniState = "not available";
                OmniFingerprint = "-";
                OmniAddress = "-";
                OmniHint = "OmniLink status could not be read: " + omniError.Message;
            }

            // The browser half. The state comes from the status call this tick already made - one extra admin
            // request per tick was enough to hit the API's rate limit, and the confirmation card then showed a
            // stale row with the API answering 429 (run 52798400542). The two paths do not move during a run,
            // so they are read once.
            try
            {
                if (_browserPaths is null)
                {
                    var once = await _api.GetBrowserAsync();
                    _browserPaths = new BrowserPaths(once?.ExtensionPath, once?.ExtensionInstalled ?? false);
                }
                ApplyBrowser(status?.BrowserConnected ?? false, status?.BrowserExtensions ?? Array.Empty<string>());
            }
            catch (Exception browserError)
            {
                BrowserState = "not available";
                BrowserHint = "Browser status could not be read: " + browserError.Message;
                BrowserFolder = "-";
            }

            // Peer keys are read separately: the status can be fine while this route is missing, and a
            // dashboard that hides the pending list because the fingerprint failed would hide the decision.
            try
            {
                var peers = await _api.GetOmniPeersAsync();
                var rows = (peers?.Pending ?? Array.Empty<OmniPeerDto>())
                    .Select(row => new OmniPendingPeerRow(row, AnswerOmniPeerAsync))
                    .ToList();
                var unchanged = rows.Count == OmniPendingPeers.Count
                    && rows.Select(r => r.Fingerprint).SequenceEqual(OmniPendingPeers.Select(p => p.Fingerprint));
                if (!unchanged) Replace(OmniPendingPeers, rows);

                var pinned = (peers?.Pinned ?? Array.Empty<OmniPinnedDto>())
                    .Select(row => new OmniPinnedPeerRow(row, CloseOmniSessionAsync))
                    .ToList();
                var pinnedSame = pinned.Count == OmniPinnedPeers.Count
                    && pinned.Select(r => r.Fingerprint).SequenceEqual(OmniPinnedPeers.Select(p => p.Fingerprint));
                if (!pinnedSame) Replace(OmniPinnedPeers, pinned);
                OmniSessionHint = OmniPinnedPeers.Count switch
                {
                    0 => "No client key is paired yet. This is about keys that connect to the bridge (a desktop "
                        + "or a partner), not the phone page: a phone that paired there is listed under PHONES "
                        + "below. Closing a session ends a live connection; removing a pin stops the next one.",
                    1 => "Closing a session ends the live connection now and keeps the pairing, so the device "
                        + "can connect again when you allow it.",
                    _ => OmniPinnedPeers.Count + " devices are paired. Closing a session ends that device's live "
                        + "connection now and keeps its pin."
                };
                OmniPeerHint = OmniPendingPeers.Count switch
                {
                    0 => "No device is waiting to be paired. A device that connects without an approved key is refused.",
                    1 => "One device is waiting. It stays refused until you approve its key.",
                    _ => OmniPendingPeers.Count + " devices are waiting. Each one stays refused until you approve its key."
                };
            }
            catch (Exception peerError)
            {
                OmniPeerHint = "Peer keys could not be read: " + peerError.Message;
            }

            // Once per cycle: the journal is checked rather than trusted, and a broken chain has to be visible
            // where the owner already looks, not buried in a log.
            try
            {
                var audit = await _api.VerifyAuditAsync();
                AuditStatus = audit is null
                    ? "The journal check is not available on this host."
                    : audit.Ok == true
                        ? "Journal verified: " + (audit.CheckedRows ?? 0) + " rows chain back to the start."
                        : "JOURNAL BROKEN at row " + (audit.BrokenAt?.ToString() ?? "?") + ": "
                          + (string.IsNullOrWhiteSpace(audit.Reason) ? "the chain does not match" : audit.Reason);
            }
            catch (Exception auditError)
            {
                AuditStatus = "The journal could not be checked: " + auditError.Message;
            }

            try
            {
                var groups = await _api.GetGroupsAsync();
                var rows = (groups?.Groups ?? Array.Empty<GroupDto>())
                    .Select(row => new ToolGroupRow(row, SetToolGroupAsync))
                    .ToList();
                var same = rows.Count == ToolGroups.Count
                    && rows.Select(r => r.Name + r.State).SequenceEqual(ToolGroups.Select(g => g.Name + g.State));
                if (!same) Replace(ToolGroups, rows);
                ToolGroupHint = ToolGroups.Count == 0
                    ? "This host does not report tool groups."
                    : "A group that is off refuses its tools by name. Turning one on never re-enables a tool you "
                      + "turned off on its own, and writes and deletes still need the confirmation gate.";
            }
            catch (Exception groupError)
            {
                ToolGroupHint = "Tool groups could not be read: " + groupError.Message;
            }

            await LoadSavedTasksAsync();

            // Same rule as OmniLink: an optional feature, read last, and it cannot take the status down.
            try
            {
                var mobile = await _api.GetMobileAsync();
                if (mobile is null)
                {
                    MobileState = "not available";
                    MobileLink = "-";
                    MobileHint = "This bridge build has no mobile page endpoint.";
                }
                else ApplyMobile(mobile);
            }
            catch (Exception mobileError)
            {
                MobileState = "not available";
                MobileLink = "-";
                MobileHint = "The mobile page status could not be read: " + mobileError.Message;
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>
    /// The two controls on the Permissions tab, refreshed on every tick: a request waiting for an answer is
    /// only useful if it appears without the owner pressing anything, and a switch that shows a stale value
    /// is worse than no switch.
    /// </summary>
    private async Task RefreshGateAsync()
    {
        var elevation = await _api.GetElevationAsync();
        if (elevation is not null)
        {
            _elevationLoading = true;
            try { ElevationEnabled = elevation.Enabled; }
            finally { _elevationLoading = false; }
            var count = elevation.GovernedTools?.Count ?? 0;
            ElevationGoverned = count + (count == 1 ? " tool" : " tools");
            ElevationLast = string.IsNullOrWhiteSpace(elevation.LastElevatedTool)
                ? "never"
                : elevation.LastElevatedTool + " at " + ShortTime(elevation.LastElevatedAt);
        }

        var confirmations = await _api.GetConfirmationsAsync();
        if (confirmations is null)
        {
            // An older host without the route: say so instead of showing an empty list that reads as calm.
            WaitingHint = "This bridge build has no confirmation endpoint; nothing can be approved here.";
            return;
        }

        _confirmationsLoading = true;
        try { ConfirmationsEnabled = confirmations.Enabled; }
        finally { _confirmationsLoading = false; }

        var rows = (confirmations.Waiting ?? Array.Empty<ConfirmationWaitingDto>())
            .Select(row => new WaitingConfirmation(row, AnswerConfirmationAsync))
            .ToList();
        // Rebuilding the rows on every tick would swap the button under his finger while he is reaching
        // for it. The list is only replaced when what is waiting actually changed.
        var unchanged = rows.Count == Waiting.Count
            && rows.Select(r => r.Id).SequenceEqual(Waiting.Select(w => w.Id));
        if (!unchanged) Replace(Waiting, rows);

        WaitingHint = Waiting.Count switch
        {
            0 => "Nothing is waiting for you.",
            1 => "One change is waiting for your answer. It stays refused until you answer or it expires.",
            _ => Waiting.Count + " changes are waiting for your answer. Each one is refused until you answer it."
        };

        await RefreshTransfersAsync();
        await RefreshGrantsAsync();
    }

    /// <summary>
    /// The grants, and the two things he can do to one. A grant is the only way past a tap, so this list has to
    /// show exactly what it covers and when it stops - and the way to end one is on the row itself.
    /// </summary>
    private async Task RefreshGrantsAsync()
    {
        var live = await _api.GetGrantsAsync();
        var rows = live.Select(grant => new StandingGrantRow(grant, RevokeGrantAsync)).ToList();

        var unchanged = rows.Count == Grants.Count && rows.Select(r => r.Id).SequenceEqual(Grants.Select(g => g.Id));
        if (!unchanged) Replace(Grants, rows);

        GrantsHint = Grants.Count switch
        {
            0 => "Nothing runs without asking. Every change waits for you.",
            1 => "One permission runs without asking, until the time beside it.",
            _ => Grants.Count + " permissions run without asking, until the times beside them."
        };
    }

    private async Task CreateGrantAsync()
    {
        var minutes = int.TryParse(GrantMinutes, out var value) ? value : 60;
        var result = await _api.CreateGrantAsync(GrantTool?.Trim() ?? "", GrantTarget?.Trim(), minutes);
        if (result?.Error is { Length: > 0 } error)
        {
            GrantsHint = error;
            return;
        }
        GrantTool = "";
        GrantTarget = "";
        await RefreshGrantsAsync();
    }

    private async Task RevokeGrantAsync(StandingGrantRow row)
    {
        var result = await _api.RevokeGrantAsync(row.Id);
        if (result?.Error is { Length: > 0 } error)
        {
            GrantsHint = error;
            return;
        }
        await RefreshGrantsAsync();
    }

    /// <summary>
    /// The files that arrived. A file is a write to this machine, so it belongs next to the requests the owner
    /// answers rather than in a log tab: "a 40 MB file arrived from phone-1" is the sentence he needs to read.
    /// </summary>
    private async Task RefreshTransfersAsync()
    {
        var arrivals = await _api.GetTransfersAsync();
        var rows = arrivals
            .Take(8)
            .Select(row => new ReceivedFile(
                row.File,
                Size(row.Bytes),
                string.IsNullOrWhiteSpace(row.Peer) ? "unknown device" : row.Peer,
                ShortTime(row.Ts)))
            .ToList();

        // Only replace when the list actually changed: a row appearing under the cursor is a row he cannot click.
        var unchanged = rows.Count == Transfers.Count
            && rows.Select(r => r.File + r.When).SequenceEqual(Transfers.Select(t => t.File + t.When));
        if (!unchanged) Replace(Transfers, rows);

        TransfersHint = Transfers.Count switch
        {
            0 => "No files have arrived from a paired device.",
            1 => "One file has arrived. It is in the inbox folder, and its arrival is in the journal.",
            _ => Transfers.Count + " files have arrived. They are in the inbox folder, and each arrival is in the journal."
        };
    }

    /// <summary>
    /// Opens the folder files land in. It is the one action on this card that is not about a decision: the
    /// owner reads "a file arrived" and the next thing he wants is the file.
    /// </summary>
    private void OpenInbox()
    {
        try
        {
            var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var inbox = Path.Combine(data, "InstinctBridgeX", "inbox");
            Directory.CreateDirectory(inbox);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = inbox,
                UseShellExecute = true
            });
        }
        catch (Exception error)
        {
            TransfersHint = "The inbox folder could not be opened: " + error.Message;
        }
    }

    private static string Size(long bytes) => bytes switch
    {
        < 0 => "?",
        < 1024 => bytes + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#") + " KB",
        < 1024L * 1024 * 1024 => (bytes / (1024.0 * 1024)).ToString("0.#") + " MB",
        _ => (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB"
    };

    private async Task SetElevationAsync(bool enabled)
    {
        var result = await _api.SetElevationAsync(enabled);
        if (result is null)
        {
            ErrorText = "Could not change the administrator switch: " + (_api.LastError ?? "no answer");
            _elevationLoading = true;
            try { ElevationEnabled = !enabled; }
            finally { _elevationLoading = false; }
            return;
        }
        ErrorText = "";
    }

    private async Task SetConfirmationSwitchAsync(bool enabled)
    {
        var result = await _api.SetConfirmationSwitchAsync(enabled);
        if (result is null)
        {
            ErrorText = "Could not change the confirmation switch: " + (_api.LastError ?? "no answer");
            _confirmationsLoading = true;
            try { ConfirmationsEnabled = !enabled; }
            finally { _confirmationsLoading = false; }
        }
    }

    /// <summary>The owner's answer to one request. The row leaves the list the moment it is answered,
    /// rather than lingering until the next tick and looking unclicked.</summary>
    private async Task AnswerConfirmationAsync(WaitingConfirmation row, bool approve)
    {
        // The row's command is fire-and-forget (`_ = answer(...)`), so an exception thrown in here used to
        // vanish: the button took the click, nothing was sent, and the row stayed where it was with no word
        // about it. A request the owner pressed and the bridge never heard is the worst version of this
        // screen, so every way of failing lands on the same line of text.
        ConfirmationAnswerDto? answer;
        try
        {
            answer = await _api.AnswerConfirmationAsync(row.Id, approve);
        }
        catch (Exception error)
        {
            ErrorText = "Could not answer that request: " + error.Message
                + " - it may have expired; the list will refresh.";
            return;
        }
        if (answer is null)
        {
            ErrorText = "Could not answer that request: " + (_api.LastError ?? "no answer")
                + " - it may have expired; the list will refresh.";
        }
        else
        {
            ErrorText = "";
            Waiting.Remove(row);
        }
        await RefreshGateAsync();
    }

    private async Task AnswerOmniPeerAsync(OmniPendingPeerRow row, bool approve, string? tier = null)
    {
        var answer = await _api.AnswerOmniPeerAsync(row.Fingerprint, approve, tier);
        if (answer is null)
        {
            ErrorText = "Could not answer about that device: " + (_api.LastError ?? "no answer")
                + " - the list will refresh.";
        }
        else
        {
            ErrorText = "";
            OmniPendingPeers.Remove(row);
        }
        await RefreshAsync();
    }

    private async Task CloseOmniSessionAsync(OmniPinnedPeerRow row)
    {
        var answer = await _api.DisconnectOmniAsync(row.Fingerprint);
        if (answer is null || !string.IsNullOrWhiteSpace(answer.Error))
        {
            ErrorText = "Could not close that session: "
                + (answer?.Error ?? _api.LastError ?? "no answer") + " - the list will refresh.";
        }
        else
        {
            ErrorText = "";
            OmniSessionHint = "Session closed for " + row.Short + ". The pairing is unchanged, so it can "
                + "connect again when you allow it. It is written in the journal.";
        }
        await RefreshAsync();
    }

    private string _savedTaskName = "";
    public string SavedTaskName { get => _savedTaskName; set => Set(ref _savedTaskName, value); }

    private string _savedTaskTool = "";
    public string SavedTaskTool { get => _savedTaskTool; set => Set(ref _savedTaskTool, value); }

    private string _savedTaskArguments = "";
    public string SavedTaskArguments { get => _savedTaskArguments; set => Set(ref _savedTaskArguments, value); }

    private string _savedTaskHint = "";
    public string SavedTaskHint { get => _savedTaskHint; private set => Set(ref _savedTaskHint, value); }

    private async Task LoadSavedTasksAsync()
    {
        try
        {
            var list = await _api.GetSavedTasksAsync();
            if (list?.Tasks is null) { SavedTaskHint = "This bridge build has no saved task list."; return; }
            var rows = list.Tasks.Select(row => new SavedTaskRow(row, RemoveSavedTaskAsync)).ToList();
            var unchanged = rows.Count == SavedTasks.Count && rows.Select(r => r.Id).SequenceEqual(SavedTasks.Select(r => r.Id));
            if (!unchanged) Replace(SavedTasks, rows);
            SavedTaskHint = SavedTasks.Count == 0
                ? "Nothing is saved yet. A saved task is the only way the phone can start work, and it may only use a tool that needs no confirmation."
                : SavedTasks.Count + " task(s) the phone may start. Everything else stays on this machine.";
        }
        catch (Exception error)
        {
            SavedTaskHint = "The saved task list could not be read: " + error.Message;
        }
    }

    private async Task AddSavedTaskAsync()
    {
        var result = await _api.AddSavedTaskAsync(SavedTaskName, SavedTaskTool, SavedTaskArguments);
        if (result is null)
        {
            SavedTaskHint = "Could not save that: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        if (result.Error is { Length: > 0 })
        {
            SavedTaskHint = result.Error;
            return;
        }
        SavedTaskName = "";
        SavedTaskTool = "";
        SavedTaskArguments = "";
        await LoadSavedTasksAsync();
    }

    private async Task RemoveSavedTaskAsync(SavedTaskRow row)
    {
        var result = await _api.RemoveSavedTaskAsync(row.Id);
        if (result is null) SavedTaskHint = "Could not remove that: " + (_api.LastError ?? "the bridge did not answer");
        await LoadSavedTasksAsync();
    }

    private async Task EnablePhonePageAsync()
    {
        var result = await _api.SetMobileEnabledAsync(true);
        if (result is null)
        {
            ErrorText = "Could not turn the phone page on: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        ErrorText = "";
        await RefreshAsync();
        // The page is on, so give him the thing he actually needs next: a code, and with it the link and
        // the picture. One press, then a phone pointed at the screen.
        if (string.IsNullOrWhiteSpace(MobilePairingCode)) await RegenerateMobileLinkAsync();
    }

    private async Task CreatePairingAsync()
    {
        var pairing = await _api.CreatePairingAsync();
        if (pairing is null)
        {
            PairingCode = "-";
            PairingExpiry = "Could not issue a code: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        PairingCode = pairing.Code;
        // "Valid until -" was what this printed when the bridge issued a code without an expiry in the
        // answer: the sentence kept its slot and lost its fact. When there is no time to show, the line
        // says what the code is instead of showing a dash where a time belongs.
        var expires = DateTimeOffset.TryParse(pairing.ExpiresAt, out var expiry)
            ? expiry.ToLocalTime().ToString("HH:mm:ss")
            : "";
        PairingExpiry = expires.Length == 0
            ? "Single use - paste it into the client once."
            : "Valid until " + expires + " - paste it into the client once.";
    }

    /// <summary>
    /// Redraws the QR from the code on screen and the address the tunnel is on. No code, or no address,
    /// means no picture: a QR for a link that goes nowhere is worse than none, because the owner would
    /// scan it and get an error he cannot explain.
    /// </summary>
    private void RefreshPairingQr()
    {
        // The local network first. A phone on the same WiFi opens this machine directly, so the picture
        // carries that address and nothing else has to be running for it to work. The tunnel is only the
        // origin when there is no local address to give.
        var origin = MobileLanOrigin.Length > 0 ? MobileLanOrigin : TunnelOrigin;
        var link = Services.PairingQr.LinkFor(origin, MobilePairingCode);
        if (link.Length == 0)
        {
            PairingQr = null;
            PairingQrHint = string.IsNullOrWhiteSpace(origin)
                ? "The code above is typed on the phone. A QR appears once this machine has an address on your network."
                : "Press New code for a code a phone can scan.";
            return;
        }

        PairingQr = Services.PairingQr.ForLink(link);
        PairingQrHint = HasPairingQr
            ? "Scan this with a phone camera to pair without typing anything."
            : "This build could not draw the code as a QR; the code above still pairs the phone.";
    }

    /// <summary>
    /// The address a phone on this WiFi opens. Empty when this machine has no private address to give, in
    /// which case the tunnel origin is used instead.
    /// </summary>
    private string _mobileLanOrigin = "";
    public string MobileLanOrigin { get => _mobileLanOrigin; private set => Set(ref _mobileLanOrigin, value); }

    /// <summary>The public origin an agent outside this machine has to use. Empty when the tunnel has
    /// never run and has no configured hostname, in which case the prompt would be useless.</summary>
    private string _tunnelOrigin = "";
    public string TunnelOrigin { get => _tunnelOrigin; private set => Set(ref _tunnelOrigin, value); }

    /// <summary>
    /// Mint a code and put the whole paste-ready prompt on the clipboard. Minting at click time is the
    /// point: a code left over from an earlier visit is expired or spent, and the user would paste a
    /// dead one into the agent and get a 400 they cannot explain.
    /// </summary>
    private void ApplyMobile(MobileStatusDto mobile)
    {
        MobilePageOn = mobile.Enabled;
        ApplyControlRows();
        if (!mobile.Enabled)
        {
            MobileState = "off";
            MobileLink = "-";
            MobileLanOrigin = "";
            MobilePairingCode = "";
            RefreshPairingQr();
            MobileHint = "The page is off, so nothing answers at its address. Press Enable phone page: it turns the page on "
                + "now, without a restart, and gives you a code and a QR to pair with.";
            return;
        }
        // A sentence, not the word "on". The card printed the bare state under its label, so the tab read
        // "READ-ONLY PAGE FOR A PHONE" and then a lone "on" with nothing saying what was on - the owner
        // read it as a stray toggle with no label. The state now says what it is about.
        MobileState = string.IsNullOrWhiteSpace(mobile.ExpiresAt)
            ? "The phone page is on."
            : "The phone page is on. This phone session ends " + FriendlyTime(mobile.ExpiresAt) + ".";
        // Said only when there is something to say, so a quiet queue leaves the card exactly as it was.
        if (mobile.CommandsWaiting > 0)
        {
            var since = string.IsNullOrWhiteSpace(mobile.OldestCommandAt)
                ? "."
                : " (since " + FriendlyTime(mobile.OldestCommandAt) + ").";
            MobileState += mobile.CommandsWaiting == 1
                ? " 1 instruction from the phone is waiting for the agent" + since
                : " " + mobile.CommandsWaiting + " instructions from the phone are waiting for the agent" + since;
        }
        MobileLanOrigin = (mobile.LanOrigin ?? "").TrimEnd('/');
        // The address line shows the link a phone opens, and with the local network first that link now
        // begins with the address he types: http://192.168.x.y:8788/m/pair/CODE. With no code in hand the
        // line shows the page itself, which is the other thing worth reading off this window.
        MobileLink = !string.IsNullOrWhiteSpace(mobile.Url) ? mobile.Url!
            : !string.IsNullOrWhiteSpace(mobile.LanPageUrl) ? mobile.LanPageUrl!
            : !string.IsNullOrWhiteSpace(mobile.PageUrl) ? mobile.PageUrl!
            : "-";
        MobilePairingCode = mobile.PairingCode ?? "";
        RefreshPairingQr();

        MobileSessions.Clear();
        foreach (var session in mobile.Sessions ?? new List<MobileSessionDto>())
        {
            var id = session.Id;
            MobileSessions.Add(new MobileSessionRow(
                id,
                session.Label,
                "paired " + ShortTime(session.CreatedAt) + " · last used " + ShortTime(session.LastUsedAt),
                new RelayCommand(() => _ = RevokeMobileSessionAsync(id))));
        }
        if (MobileSessions.Count == 0) MobileSessions.Add(new MobileSessionRow("", "No phone is paired.", "", new RelayCommand(() => { })));
        // New code issues a fresh code; it does not touch a session a phone already holds. Saying otherwise
        // in this line would be a claim about a button that does not do it.
        // A friendly time, not the ISO stamp the bridge sends. The card printed
        // "expires 2026-12-26T05:39:59.5068438+00:00", which is the same defect as the clipped line above it,
        // one sentence further down. When the bridge sends no time, the sentence says so without a hole.
        var codeExpiry = FriendlyTime(mobile.PairingExpiresAt);
        // Where to open it comes first, in the sentence the owner actually reads: on the same WiFi this
        // machine answers the phone directly, and the tunnel is only for when he is away from it.
        // Two sentences, not four: the address and what to expect on the way in. The tunnel has its own card
        // and its own sentence, and a hint that grows a line pushes the code below the fold on a small window.
        var reach = string.IsNullOrWhiteSpace(mobile.LanPageUrl)
            ? ""
            : "On the same WiFi open " + mobile.LanPageUrl + " - no tunnel needed, one certificate warning "
              + "(Advanced, then Proceed). ";
        var outside = "";
        MobileHint = reach + (string.IsNullOrWhiteSpace(mobile.PairingCode)
            ? "Press New code for a code to type on the phone."
            : "Type " + mobile.PairingCode + " on the phone, or open the link once: the code works one time and "
              + (codeExpiry.Length == 0 ? "expires shortly." : "expires " + codeExpiry + ".")
              + " The phone then keeps its own session until it expires.") + outside;
    }

    private async Task RevokeMobileSessionAsync(string id)
    {
        var result = await _api.RevokeMobileSessionAsync(id);
        if (result is null)
        {
            MobileHint = "Could not revoke that session: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        ApplyMobile(result);
        MobileHint = "That phone is cut off. It has to pair again with a new code.";
    }

    private async Task CopyMobileLinkAsync()
    {
        var mobile = await _api.GetMobileAsync();
        if (mobile is null || !mobile.Enabled || string.IsNullOrWhiteSpace(mobile.Url))
        {
            MobileHint = "There is no link to copy: the page is off, or the bridge has not issued one yet.";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(mobile.Url!);
            var linkExpiry = FriendlyTime(mobile.ExpiresAt);
            MobileHint = linkExpiry.Length == 0
                ? "Link copied. It expires on its own."
                : "Link copied. It expires " + linkExpiry + ".";
        }
        catch (Exception error)
        {
            // The clipboard can be locked by another process; the link is still worth handing over.
            MobileHint = "Could not use the clipboard (" + error.Message + "). The link is: " + mobile.Url;
        }
    }

    /// <summary>
    /// Signs out every phone in one press. It exists because the honest answer to "I think someone else
    /// has my phone" is one button, not a list of rows to review while deciding.
    /// </summary>
    private async Task SignOutEveryPhoneAsync()
    {
        var mobile = await _api.SignOutEveryPhoneAsync();
        if (mobile is null)
        {
            MobileHint = "The bridge did not answer, so no phone was signed out.";
            return;
        }
        ApplyMobile(mobile);
        MobileHint = "Every phone is signed out. Each one needs a new code to come back.";
    }

    private async Task RegenerateMobileLinkAsync()
    {
        var mobile = await _api.RegenerateMobileAsync();
        if (mobile is null)
        {
            MobileHint = "The bridge did not answer, so the previous link still works.";
            return;
        }
        ApplyMobile(mobile);
        MobileHint = "A new link was issued; the previous one stopped working.";
    }

    private async Task CopyAgentPromptAsync()
    {
        await CreatePairingAsync();
        if (string.IsNullOrWhiteSpace(PairingCode) || PairingCode == "-")
        {
            PairingExpiry = "No prompt was copied: no pairing code could be issued.";
            return;
        }
        // The tunnel first, because an agent may be anywhere; the local network second, because an agent
        // running on this machine or on the same WiFi does not need a public address at all - and with the
        // tunnel never connected there was nothing to copy, which reads as "the bridge cannot do this".
        // An address the probe has not answered from is never handed to an agent: a prompt that copies a URL nobody
        // answers spends the pairing code in it. The tunnel's address is used only while the bridge's own probe says
        // it answers; otherwise the local-network address, and otherwise a sentence.
        var origin = TunnelAnswering && !string.IsNullOrWhiteSpace(TunnelOrigin) ? TunnelOrigin : MobileLanOrigin;
        if (string.IsNullOrWhiteSpace(origin))
        {
            PairingExpiry = "No prompt was copied: this machine has no address for an agent to fetch. Press Connect "
                + "under Internet Access to publish one, or join a network so the local address appears here.";
            return;
        }

        var prompt = Bridge.Core.AgentPrompt.Compose(origin, PairingCode);
        try
        {
            System.Windows.Clipboard.SetText(prompt);
            PairingExpiry = "Agent prompt copied, with a fresh code valid for five minutes and the address "
                + origin + ". Paste it into the agent you want to connect."
                // A free tunnel answers a non-browser client with its own warning page. The prompt already tells the
                // agent to send the header; this is the same fact said to the person, so a failed first try reads
                // as the tunnel's warning rather than as a broken bridge.
                + (string.Equals(origin, TunnelOrigin, StringComparison.OrdinalIgnoreCase)
                    ? " This is the tunnel address, so the agent must send the ngrok-skip-browser-warning header - "
                      + "a free tunnel otherwise answers with its own warning page instead of the document."
                    : "");
        }
        catch (Exception error)
        {
            // The clipboard can be locked by another process. The prompt is still worth handing over.
            PairingExpiry = "Could not use the clipboard (" + error.Message + "). The prompt is: " + prompt;
        }
    }

    private async Task ChangeProfileAsync(string name)
    {
        var result = await _api.SetProfileAsync(name);
        if (result is null)
        {
            ErrorText = "Could not change the permission profile: " + (_api.LastError ?? "no answer");
            return;
        }
        ErrorText = "";
        Profile = result.Active;
    }

    /// <summary>
    /// The client list, and what to do when one is revoked. The answer says how much was stopped - a client with a call
    /// already inside a tool is not stopped by deleting its token - so the status line can report it instead of leaving
    /// the owner to wonder whether the write landed.
    /// </summary>
    private async Task RefreshClientsAsync()
    {
        Replace(Clients, (await _api.GetClientsAsync()).Select(c => new ClientRow(c, RevokeClientAsync)));
        Raise(nameof(NoClients));
    }

    public bool NoClients => Clients.Count == 0;

    /// <summary>True when nothing has run yet, so the Tasks tab can say so instead of showing a bare header row.</summary>
    public bool NoTasks => Tasks.Count == 0;

    private async Task RevokeClientAsync(ClientRow row)
    {
        var result = await _api.RevokeClientAsync(row.Id);
        if (result is null)
        {
            ClientsHint = "That client could not be revoked: the bridge did not answer.";
            return;
        }
        var stopped = result.StoppedCalls ?? 0;
        ClientsHint = "Revoked " + row.Name + ". "
                 + (stopped > 0
                     ? stopped + (stopped == 1 ? " call was" : " calls were") + " in flight and stopped; that write did not finish."
                     : "No call was running.")
                 + (result.ClosedRequests is > 0 ? " " + result.ClosedRequests + " waiting request(s) were closed." : "");
        await RefreshClientsAsync();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T>? items)
    {
        if (items is null) return;
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    private static string ShortTime(string? iso)
        => DateTimeOffset.TryParse(iso, out var ts) ? ts.ToLocalTime().ToString("HH:mm:ss") : "-";

    private static string FormatUptime(long seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{span.Minutes}m {span.Seconds}s";
    }

    public void Dispose() => _api.Dispose();
}
