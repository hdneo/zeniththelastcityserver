using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZenithLauncher;

internal sealed class LauncherWindow : Form
{
    private const string GameExecutable = GameModInstaller.GameExecutable;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private readonly TextBox _game = new() { AccessibleName = "Game executable" };
    private readonly TextBox _server = new() { AccessibleName = "Server hostname and optional HTTPS port" };
    private readonly TextBox _username = new() { AccessibleName = "Username", MaxLength = 128 };
    private readonly TextBox _password = new() { AccessibleName = "Password", UseSystemPasswordChar = true, MaxLength = 1024 };
    private readonly CheckBox _rememberPassword = new() { Text = "&Remember password", AutoSize = true };
    private readonly Button _browse = new() { Text = "&Browse…" };
    private readonly Button _updateMod = new() { Text = "&Install or update mod" };
    private readonly Button _createAccount = new() { Text = "&Create account…" };
    private readonly Button _play = new() { Text = "&Play" };
    private readonly Label _status = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly HashSet<string> _trustedModSources;
    private byte[]? _savedPassword;
    private bool _busy;

    public LauncherWindow()
    {
        SuspendLayout();
        Text = "Zenith Launcher";
        AutoScaleDimensions = new SizeF(7, 15);
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(500, 253);

        var settings = LauncherSettings.Load();
        _trustedModSources = new HashSet<string>(settings?.TrustedModSources ?? [], StringComparer.OrdinalIgnoreCase);
        _game.Text = settings?.Game ?? FindGame();
        _server.Text = settings?.Server ?? "127.0.0.1";
        _username.Text = settings?.Username ?? "";
        if (settings?.ReadPassword() is { } password)
        {
            _password.Text = password;
            _savedPassword = settings.SavedPassword;
            _rememberPassword.Checked = true;
        }

        AddField("&Game", _game, 14, 306);
        _browse.SetBounds(398, 12, 90, 27);
        Controls.Add(_browse);
        AddField("&Server", _server, 47, 406);
        AddField("&Username", _username, 80, 406);
        AddField("Pass&word", _password, 113, 406);
        _rememberPassword.Location = new Point(82, 140);
        _status.SetBounds(12, 163, 476, 45);
        _updateMod.SetBounds(12, 213, 175, 27);
        _createAccount.SetBounds(258, 213, 130, 27);
        _play.SetBounds(398, 213, 90, 27);
        Controls.AddRange([_rememberPassword, _status, _updateMod, _createAccount, _play]);
        AcceptButton = _play;

        _browse.Click += (_, _) => Browse();
        _createAccount.Click += (_, _) => CreateAccount();
        _updateMod.Click += async (_, _) => await UpdateModAsync();
        _play.Click += async (_, _) => await PlayAsync();
        _server.TextChanged += (_, _) =>
        {
            ClearPassword();
            _status.Text = "";
        };
        _username.TextChanged += (_, _) => ClearPassword();
        _rememberPassword.CheckedChanged += (_, _) =>
        {
            if (_rememberPassword.Checked) return;
            _savedPassword = null;
            if (!SavePreferences()) _status.Text = "Could not update launcher settings.";
        };
        ResumeLayout(performLayout: true);
    }

    private void AddField(string caption, TextBox field, int top, int width)
    {
        Controls.Add(new Label { Text = caption, AutoSize = true, Location = new Point(12, top + 4) });
        field.SetBounds(82, top, width, field.Height);
        Controls.Add(field);
    }

    private void Browse()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Find the Zenith game executable",
            Filter = $"Zenith game ({GameExecutable})|{GameExecutable}|Executables (*.exe)|*.exe",
            FileName = _game.Text,
        };
        if (picker.ShowDialog(this) == DialogResult.OK)
            _game.Text = picker.FileName;
    }

    private void CreateAccount()
    {
        if (ReadServer() is not { } server) return;

        using var dialog = new RegistrationWindow(Http, server, _username.Text.Trim());
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        _username.Text = dialog.Username;
        _password.Text = dialog.Password;
        _status.Text = SavePreferences(dialog.Password)
            ? "Account created. Click Play to sign in."
            : "Account created. Could not update launcher settings.";
        _play.Focus();
    }

    private Uri? ReadServer()
    {
        var address = _server.Text.Trim();
        if (address.IndexOfAny(['/', '\\', '?', '#', '@']) < 0 &&
            Uri.TryCreate($"https://{address}", UriKind.Absolute, out var server) && server.Port != 0 &&
            server.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return server;

        _status.Text = "Enter a server hostname and optional HTTPS port.";
        _server.Focus();
        return null;
    }

    private string? ReadGame()
    {
        var game = _game.Text.Trim().Trim('"');
        if (File.Exists(game) && Path.GetExtension(game).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(game);

        _status.Text = "Choose the Zenith game executable.";
        _game.Focus();
        return null;
    }

    private async Task PlayAsync()
    {
        if (_busy || ReadGame() is not { } game || ReadServer() is not { } server) return;

        var username = _username.Text.Trim();
        var password = _password.Text;
        if ((username.Length == 0) != (password.Length == 0))
        {
            _status.Text = "Enter both username and password to sign in.";
            (username.Length == 0 ? _username : _password).Focus();
            return;
        }

        SetBusy(true);
        try
        {
            _status.Text = "Connecting to server…";
            var configuration = await ReadConfigurationAsync(server);
            var usePublicApi = configuration?.UsePublicApi == true;
            var directApiSession = configuration is { UsePublicApi: true, DirectApiSession: true };

            _game.Text = game;
            var gameDirectory = Path.GetDirectoryName(game)!;
            if (usePublicApi && username.Length == 0)
            {
                _status.Text = "This server requires launcher sign-in.";
                _username.Focus();
                return;
            }
            _password.Clear();
            string? token = null;
            var settingsSaved = true;
            if (username.Length != 0)
            {
                _status.Text = "Signing in…";
                using var response = await Http.PostAsJsonAsync(new Uri(server, "/api/launcher/session"), new { username, password });
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    _status.Text = "Check your username and password.";
                    return;
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    _status.Text = "Too many attempts. Try again in a minute.";
                    return;
                }
                if (response.IsSuccessStatusCode)
                    token = (await response.Content.ReadFromJsonAsync<SignInResponse>())?.Token;
                if (string.IsNullOrEmpty(token))
                {
                    _status.Text = "Server did not accept launcher sign-in.";
                    return;
                }
                settingsSaved = SavePreferences(password);
                if (_rememberPassword.Checked && settingsSaved)
                    _password.Text = password;
                password = "";
            }

            using var gameLock = usePublicApi ? GameModInstaller.LockGame(game) : null;
            if (usePublicApi)
            {
                var release = await GetTrustedReleaseAsync(server, configuration!.ModUpdatesEnabled, directApiSession);
                await InstallModAsync(game, server, release, directApiSession);
            }

            _status.Text = "Starting Zenith…";
            await using var proxy = directApiSession ? null : new ClientProxy(server, Http, token, usePublicApi);
            var start = new ProcessStartInfo(game)
            {
                UseShellExecute = false,
                WorkingDirectory = gameDirectory,
            };
            if (proxy is not null)
            {
                start.Environment["HTTPS_PROXY"] = proxy.Start().AbsoluteUri.TrimEnd('/');
                start.Environment["NO_PROXY"] = "";
            }
            start.Environment.Remove("ZENITH_API_ORIGIN");
            start.Environment.Remove("ZENITH_VOICE_ENABLED");
            start.Environment.Remove("ZENITH_API_SESSION");
            if (usePublicApi)
            {
                start.Environment["ZENITH_API_ORIGIN"] = server.GetLeftPart(UriPartial.Authority);
                if (directApiSession) start.Environment["ZENITH_API_SESSION"] = token!;
                if (configuration!.VoiceEnabled)
                    start.Environment["ZENITH_VOICE_ENABLED"] = "1";
            }

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Zenith did not start.");
            gameLock?.Dispose();
            if (username.Length == 0) settingsSaved = SavePreferences();
            _status.Text = settingsSaved
                ? "Game running."
                : "Game running. Could not update launcher settings.";
            await process.WaitForExitAsync();
            _status.Text = process.ExitCode == 0 ? "Game closed." : $"Game exited with code {process.ExitCode}.";
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            _status.Text = "Windows could not verify the HTTPS certificate. Check the server hostname.";
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } statusCode)
        {
            _status.Text = $"The server returned HTTP {(int)statusCode}. Try again once the server is available.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _status.Text = "Could not sign in over HTTPS.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or SocketException or IOException or
            UnauthorizedAccessException or InvalidDataException or BadImageFormatException)
        {
            _status.Text = $"Could not start Zenith. {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task UpdateModAsync()
    {
        if (_busy || ReadGame() is not { } game || ReadServer() is not { } server) return;

        SetBusy(true);
        try
        {
            _status.Text = "Connecting to server…";
            var configuration = await ReadConfigurationAsync(server);
            var usePublicApi = configuration?.UsePublicApi == true;
            var directApiSession = configuration is { UsePublicApi: true, DirectApiSession: true };
            var release = await GetTrustedReleaseAsync(server, usePublicApi && configuration!.ModUpdatesEnabled, directApiSession);

            using var gameLock = GameModInstaller.LockGame(game);
            var updated = await InstallModAsync(game, server, release, directApiSession);
            _status.Text = !usePublicApi ? "Mod ready. The server needs public API TLS to use it."
                : updated ? "Zenith mod updated from the server."
                : "The Zenith mod is ready.";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or
            Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or
            InvalidDataException or BadImageFormatException)
        {
            _status.Text = $"Could not prepare the Zenith mod. {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task<ClientModRelease?> GetTrustedReleaseAsync(Uri server, bool enabled, bool directApiSession)
    {
        if (!enabled) return null;

        _status.Text = "Checking for Zenith mod updates…";
        var release = await ClientModRelease.CheckAsync(Http, server);
        if (release is null) return null;
        if (directApiSession && release.AssemblyMajor < GameModInstaller.DirectSessionAssemblyMajor)
            throw new InvalidDataException("The server's Zenith mod release needs an update to support its direct HTTPS session.");

        var origin = server.GetLeftPart(UriPartial.Authority);
        if (_trustedModSources.Contains(origin)) return release;

        var answer = MessageBox.Show(this,
            $"Allow {origin} to install future Zenith mod updates automatically? Updates can run code on this PC.",
            "Trust this mod update source?", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return null;

        _trustedModSources.Add(origin);
        SavePreferences();
        return release;
    }

    private Task<bool> InstallModAsync(string game, Uri server, ClientModRelease? release, bool directApiSession)
    {
        var progress = new Progress<string>(message => _status.Text = message);
        return Task.Run(() => GameModInstaller.EnsureInstalledAsync(game, Http, server, release, directApiSession, progress));
    }

    private static async Task<LauncherConfiguration?> ReadConfigurationAsync(Uri server)
    {
        using var response = await Http.GetAsync(new Uri(server, "/api/launcher/config"));
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LauncherConfiguration>()
            ?? throw new JsonException("The launcher configuration is empty.");
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _game.Enabled = _server.Enabled = _username.Enabled = _password.Enabled =
            _rememberPassword.Enabled = _browse.Enabled = _updateMod.Enabled = _createAccount.Enabled = _play.Enabled = !busy;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _status.Text = "Close the game or wait for the current operation.";
        }
        base.OnFormClosing(e);
        if (!e.Cancel) SavePreferences();
    }

    private static string FindGame()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
            {
                var adjacent = Path.Combine(folder.FullName, GameExecutable);
                if (File.Exists(adjacent)) return adjacent;
                var workspaceGame = Path.Combine(folder.FullName, "Zenith MMO", GameExecutable);
                if (File.Exists(workspaceGame)) return workspaceGame;
            }
        }
        return "";
    }

    private void ClearPassword()
    {
        _savedPassword = null;
        _password.Clear();
    }

    private bool SavePreferences(string? verifiedPassword = null)
    {
        var settings = new LauncherSettings(_game.Text.Trim(), _server.Text.Trim(), _username.Text.Trim(), _savedPassword,
            _trustedModSources.ToArray());
        try
        {
            if (_rememberPassword.Checked && verifiedPassword is not null)
                settings = settings.WithPassword(verifiedPassword);
            settings.Save();
            _savedPassword = settings.SavedPassword;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { return false; }
    }

    private sealed record SignInResponse(string? Token);
    private sealed record LauncherConfiguration(bool UsePublicApi, bool VoiceEnabled, bool ModUpdatesEnabled, bool DirectApiSession);
}
