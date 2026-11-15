using System.Net;
using System.Net.Http.Json;

namespace ZenithLauncher;

internal sealed class RegistrationWindow : Form
{
    private readonly TextBox _username = new() { AccessibleName = "Username", MaxLength = 24 };
    private readonly TextBox _password = new() { AccessibleName = "Password", UseSystemPasswordChar = true, MaxLength = 1024 };
    private readonly TextBox _confirm = new() { AccessibleName = "Confirm password", UseSystemPasswordChar = true, MaxLength = 1024 };
    private readonly Label _status = new() { AutoEllipsis = true };
    private readonly Button _create = new() { Text = "&Create account" };
    private readonly Button _cancel = new() { Text = "Cancel", DialogResult = DialogResult.Cancel };
    private bool _sending;

    public string Username => _username.Text.Trim();
    public string Password => _password.Text;

    public RegistrationWindow(HttpClient http, Uri server, string username)
    {
        SuspendLayout();
        Text = "Create a Zenith account";
        AutoScaleDimensions = new SizeF(7, 15);
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 250);
        _username.Text = username.Length <= _username.MaxLength ? username : "";

        var destination = new Label { Text = $"Server: {server.Authority}", AutoEllipsis = true };
        destination.SetBounds(12, 14, 416, 20);
        Controls.Add(destination);
        AddField("&Username", _username, 43);
        AddField("&Password", _password, 76);
        AddField("C&onfirm password", _confirm, 109);
        var rules = new Label { Text = "Username: 3–24 letters, numbers or underscores.\r\nPassword: at least 15 characters." };
        rules.SetBounds(12, 144, 416, 37);
        _status.SetBounds(12, 184, 416, 22);
        _create.SetBounds(215, 211, 123, 27);
        _cancel.SetBounds(348, 211, 80, 27);
        Controls.AddRange([rules, _status, _create, _cancel]);
        AcceptButton = _create;
        CancelButton = _cancel;
        _create.Click += async (_, _) => await RegisterAsync(http, server);
        ResumeLayout(performLayout: true);
    }

    private void AddField(string caption, TextBox field, int top)
    {
        Controls.Add(new Label { Text = caption, AutoSize = true, Location = new Point(12, top + 4) });
        field.SetBounds(128, top, 300, field.Height);
        Controls.Add(field);
    }

    private async Task RegisterAsync(HttpClient http, Uri server)
    {
        var username = Username;
        var password = Password;
        if (username.Length == 0 || password.Length == 0)
        {
            _status.Text = "Enter a username and password.";
            return;
        }
        if (password != _confirm.Text)
        {
            _status.Text = "The passwords do not match.";
            _confirm.Focus();
            return;
        }

        _sending = true;
        _username.Enabled = _password.Enabled = _confirm.Enabled = _create.Enabled = _cancel.Enabled = false;
        _status.Text = "Creating account…";
        try
        {
            using var response = await http.PostAsJsonAsync(new Uri(server, "/api/launcher/register"), new { username, password });
            if (response.StatusCode == HttpStatusCode.Created)
            {
                _sending = false;
                DialogResult = DialogResult.OK;
                return;
            }

            _status.Text = response.StatusCode switch
            {
                HttpStatusCode.BadRequest => "Check the username and password requirements.",
                HttpStatusCode.Conflict => "That username is already taken.",
                HttpStatusCode.TooManyRequests => "Too many attempts. Try again in a minute.",
                _ => "This server did not accept account registration.",
            };
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            _status.Text = "HTTPS certificate error. Install the server certificate first.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _status.Text = "Could not register over HTTPS.";
        }
        finally
        {
            _sending = false;
            _username.Enabled = _password.Enabled = _confirm.Enabled = _create.Enabled = _cancel.Enabled = true;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_sending && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }
}
