using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace ZenithLauncher;

internal sealed class LauncherWindow : Form
{
    private const string GameExecutable = "UnityClient@Windows.exe";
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
    private readonly Button _installCertificate = new() { Text = "&Install server certificate…" };
    private readonly Button _removeCertificate = new() { Text = "Remove server cer&tificate…" };
    private readonly Button _createAccount = new() { Text = "&Create account…" };
    private readonly Button _play = new() { Text = "&Play" };
    private readonly Label _status = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private byte[]? _savedPassword;
    private readonly List<InstalledServerCertificate> _installedCertificates;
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
        ClientSize = new Size(500, 269);

        var settings = LauncherSettings.Load();
        _installedCertificates = [.. settings?.InstalledCertificates ?? []];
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
        _status.SetBounds(12, 163, 476, 27);
        _installCertificate.SetBounds(12, 195, 176, 27);
        _removeCertificate.SetBounds(198, 195, 185, 27);
        _createAccount.SetBounds(258, 230, 130, 27);
        _play.SetBounds(398, 230, 90, 27);
        Controls.AddRange([_rememberPassword, _status, _installCertificate, _removeCertificate, _createAccount, _play]);
        AcceptButton = _play;

        _browse.Click += (_, _) => Browse();
        _installCertificate.Click += async (_, _) => await InstallCertificateAsync();
        _removeCertificate.Click += async (_, _) => await RemoveCertificatesAsync();
        _createAccount.Click += (_, _) => CreateAccount();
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

    private async Task InstallCertificateAsync()
    {
        if (_busy || ReadServer() is not { } server) return;

        SetBusy(true);
        _status.Text = "Getting server certificate…";
        try
        {
            using var certificate = await DownloadCertificateAsync(server) ?? await ChooseCertificateAsync(server);
            if (certificate is null)
            {
                _status.Text = "Certificate installation cancelled.";
                return;
            }

            using var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            roots.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
            using var alreadyInstalled = ServerCertificate.FindInstalled(roots, fingerprint);
            if (alreadyInstalled is not null)
            {
                _status.Text = "This certificate is already installed.";
                return;
            }
            roots.Close();

            var answer = MessageBox.Show(this,
                $"Trust this CA for {server.Authority}?\r\n\r\n{certificate.Subject}\r\nSHA-256: {fingerprint}\r\n\r\n" +
                "Compare this fingerprint with the one provided by your server operator. " +
                "Windows apps that use your account’s trust store could trust certificates issued by this CA for any website.",
                "Install server certificate", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                _status.Text = "Certificate installation cancelled.";
                return;
            }

            roots.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            using var installedWhileConfirming = ServerCertificate.FindInstalled(roots, fingerprint);
            if (installedWhileConfirming is not null)
            {
                _status.Text = "This certificate is already installed.";
                return;
            }

            roots.Add(certificate);
            using var added = ServerCertificate.FindInstalled(roots, fingerprint);
            if (added is null)
            {
                _status.Text = "Windows did not install the certificate.";
                return;
            }

            var entry = new InstalledServerCertificate(server.Authority, fingerprint);
            _installedCertificates.RemoveAll(item => item.Sha256 == fingerprint);
            _installedCertificates.Add(entry);
            if (!SavePreferences())
            {
                roots.Remove(added);
                _installedCertificates.Remove(entry);
                _status.Text = "Settings could not be saved. Certificate installation was undone.";
                return;
            }
            _status.Text = "Certificate installed for your Windows account.";
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _status.Text = "Could not install this CA certificate.";
            MessageBox.Show(this, ex.Message, "Install server certificate", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task RemoveCertificatesAsync()
    {
        if (_busy || ReadServer() is not { } server) return;

        SetBusy(true);
        _status.Text = "Checking server certificate…";
        try
        {
            using var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            roots.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var fingerprints = _installedCertificates
                .Where(item => item is not null && string.Equals(item.Server, server.Authority, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Sha256)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(fingerprint =>
                {
                    using var installed = ServerCertificate.FindInstalled(roots, fingerprint);
                    return installed is not null;
                })
                .ToArray();
            if (fingerprints.Length == 0)
            {
                // Earlier builds and manual installs can leave a trusted CA without a launcher record.
                using var certificate = await DownloadCertificateAsync(server) ?? await ChooseCertificateAsync(server);
                if (certificate is null)
                {
                    _status.Text = "Certificate removal cancelled.";
                    return;
                }
                fingerprints = [certificate.GetCertHashString(HashAlgorithmName.SHA256)];
            }

            using var machineRoots = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            machineRoots.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var removable = new List<string>();
            var machineCopyFound = false;
            foreach (var fingerprint in fingerprints)
            {
                using var machineCopy = ServerCertificate.FindInstalled(machineRoots, fingerprint);
                if (machineCopy is not null)
                {
                    machineCopyFound = true;
                    continue;
                }

                using var installed = ServerCertificate.FindInstalled(roots, fingerprint);
                if (installed is not null) removable.Add(fingerprint);
            }
            if (removable.Count == 0)
            {
                _status.Text = machineCopyFound
                    ? "Certificate is trusted machine-wide. Use Windows Certificate Manager."
                    : "No matching certificate is installed for your Windows account.";
                return;
            }

            var answer = MessageBox.Show(this,
                $"Remove the CA certificates for {server.Authority} from your Windows account?\r\n\r\n" +
                $"SHA-256 fingerprints:\r\n{string.Join("\r\n", removable)}\r\n\r\n" +
                "This can also affect other apps or servers that use the same certificates.",
                "Remove server certificates", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                _status.Text = "Certificate removal cancelled.";
                return;
            }

            roots.Close();
            roots.Open(OpenFlags.ReadWrite | OpenFlags.OpenExistingOnly);
            var removalBlocked = false;
            foreach (var fingerprint in removable)
            {
                using var machineCopy = ServerCertificate.FindInstalled(machineRoots, fingerprint);
                if (machineCopy is not null)
                {
                    machineCopyFound = true;
                    continue;
                }

                using var installed = ServerCertificate.FindInstalled(roots, fingerprint);
                if (installed is not null) roots.Remove(installed);
                using var remaining = ServerCertificate.FindInstalled(roots, fingerprint);
                if (remaining is not null)
                {
                    removalBlocked = true;
                    continue;
                }
                _installedCertificates.RemoveAll(item => item is not null &&
                    string.Equals(item.Sha256, fingerprint, StringComparison.OrdinalIgnoreCase));
            }
            _status.Text = !SavePreferences() ? "Could not update launcher settings."
                : removalBlocked ? "Windows kept a certificate in the trust store."
                : machineCopyFound ? "A machine-wide certificate is still trusted."
                : "Server certificates removed from your Windows account.";
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            SavePreferences();
            _status.Text = "Could not remove the server certificate.";
            MessageBox.Show(this, ex.Message, "Remove server certificates", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static async Task<X509Certificate2?> DownloadCertificateAsync(Uri server)
    {
        using var timeout = new CancellationTokenSource(Http.Timeout);
        try
        {
            using var response = await Http.GetAsync(new Uri(server, "/api/launcher/certificate"),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/pkix-cert")
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await ServerCertificate.ReadAsync(stream, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return null; }
    }

    private async Task<X509Certificate2?> ChooseCertificateAsync(Uri server)
    {
        using var picker = new OpenFileDialog
        {
            Title = $"Select the public .cer from {server.Authority}",
            Filter = "Certificate (*.cer)|*.cer",
            FileName = "zenith-local-ca.cer",
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return null;

        await using var stream = File.OpenRead(picker.FileName);
        return await ServerCertificate.ReadAsync(stream);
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

    private async Task<bool> CheckServerCertificateAsync(Uri server)
    {
        _status.Text = "Checking server certificate…";
        try
        {
            using var certificate = await DownloadCertificateAsync(server) ?? await ChooseCertificateAsync(server);
            if (certificate is null)
            {
                _status.Text = "Could not check the certificate. Use Install server certificate.";
                return false;
            }

            using var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            roots.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            using var installed = ServerCertificate.FindInstalled(roots, certificate.GetCertHashString(HashAlgorithmName.SHA256));
            if (installed is not null) return true;

            _status.Text = "Server certificate missing. Select Install server certificate.";
            return false;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _status.Text = "Could not verify the server certificate.";
            return false;
        }
    }

    private async Task PlayAsync()
    {
        if (_busy) return;

        var game = _game.Text.Trim().Trim('"');
        if (!File.Exists(game) || !Path.GetExtension(game).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "Choose the Zenith game executable.";
            _game.Focus();
            return;
        }

        if (ReadServer() is not { } server) return;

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
            if (!await CheckServerCertificateAsync(server)) return;

            _password.Clear();
            game = Path.GetFullPath(game);
            _game.Text = game;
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

            _status.Text = "Starting Zenith…";
            await using var proxy = new ClientProxy(server, Http, token);
            var proxyAddress = proxy.Start();
            var start = new ProcessStartInfo(game)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(game)!,
            };
            start.Environment["HTTPS_PROXY"] = proxyAddress.AbsoluteUri.TrimEnd('/');
            start.Environment["NO_PROXY"] = "";

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Zenith did not start.");
            if (username.Length == 0) settingsSaved = SavePreferences();
            _status.Text = settingsSaved
                ? "Game running."
                : "Game running. Could not update launcher settings.";
            await process.WaitForExitAsync();
            _status.Text = process.ExitCode == 0 ? "Game closed." : $"Game exited with code {process.ExitCode}.";
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            _status.Text = "HTTPS certificate error. Use Install server certificate.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _status.Text = "Could not sign in over HTTPS.";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or SocketException or IOException)
        {
            _status.Text = $"Could not start Zenith. {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _game.Enabled = _server.Enabled = _username.Enabled = _password.Enabled =
            _rememberPassword.Enabled = _browse.Enabled = _installCertificate.Enabled =
            _removeCertificate.Enabled = _createAccount.Enabled = _play.Enabled = !busy;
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
        var settings = new LauncherSettings(_game.Text.Trim(), _server.Text.Trim(), _username.Text.Trim(), _savedPassword)
        {
            InstalledCertificates = [.. _installedCertificates],
        };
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
}
