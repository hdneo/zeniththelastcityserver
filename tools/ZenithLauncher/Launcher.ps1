$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Windows.Forms, System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$proxyPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'launch-local-client.mjs'
$settingsPath = Join-Path $env:LOCALAPPDATA 'ZenithLauncher\settings.json'
$settings = $null
try {
    if (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
        $settings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json
    }
} catch {
    # An unreadable settings file should not prevent the launcher from opening.
}

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Zenith Launcher'
$form.Font = [System.Drawing.SystemFonts]::MessageBoxFont
$form.AutoScaleMode = 'Font'
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false
$form.StartPosition = 'CenterScreen'
$form.ClientSize = New-Object System.Drawing.Size(480, 124)

$gameLabel = New-Object System.Windows.Forms.Label
$gameLabel.Text = '&Game'
$gameLabel.AutoSize = $true
$gameLabel.Location = New-Object System.Drawing.Point(12, 18)
$gameLabel.TabIndex = 0

$gameBox = New-Object System.Windows.Forms.TextBox
$gameBox.Location = New-Object System.Drawing.Point(72, 15)
$gameBox.Width = 308
$gameBox.TabIndex = 1
$gameBox.AccessibleName = 'Game executable'
$gameBox.Text = [string]$settings.game
if (-not $gameBox.Text) {
    $nearbyGame = Join-Path $PSScriptRoot '..\..\..\Zenith MMO\UnityClient@Windows.exe'
    if (Test-Path -LiteralPath $nearbyGame -PathType Leaf) {
        $gameBox.Text = (Get-Item -LiteralPath $nearbyGame).FullName
    }
}

$browseButton = New-Object System.Windows.Forms.Button
$browseButton.Text = '&Browse...'
$browseButton.SetBounds(388, 13, 80, 26)
$browseButton.TabIndex = 2

$serverLabel = New-Object System.Windows.Forms.Label
$serverLabel.Text = '&Server'
$serverLabel.AutoSize = $true
$serverLabel.Location = New-Object System.Drawing.Point(12, 52)
$serverLabel.TabIndex = 3

$serverBox = New-Object System.Windows.Forms.TextBox
$serverBox.Location = New-Object System.Drawing.Point(72, 49)
$serverBox.Width = 396
$serverBox.TabIndex = 4
$serverBox.AccessibleName = 'Server hostname and optional HTTPS port'
$serverBox.Text = '127.0.0.1'
if ($settings.server) { $serverBox.Text = [string]$settings.server }

$status = New-Object System.Windows.Forms.Label
$status.SetBounds(12, 84, 365, 28)
$status.TextAlign = 'MiddleLeft'
$status.AutoEllipsis = $true

$playButton = New-Object System.Windows.Forms.Button
$playButton.Text = '&Play'
$playButton.SetBounds(388, 85, 80, 26)
$playButton.TabIndex = 5

$form.Controls.AddRange(@($gameLabel, $gameBox, $browseButton, $serverLabel, $serverBox, $status, $playButton))
$form.AcceptButton = $playButton

$browseButton.Add_Click({
    $picker = New-Object System.Windows.Forms.OpenFileDialog
    try {
        $picker.Title = 'Find the Zenith game executable'
        $picker.Filter = 'Zenith game (UnityClient@Windows.exe)|UnityClient@Windows.exe|Executables (*.exe)|*.exe'
        if ($picker.ShowDialog($form) -eq 'OK') { $gameBox.Text = $picker.FileName }
    } finally {
        $picker.Dispose()
    }
})

$script:launchProcess = $null
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 350
$timer.Add_Tick({
    if (-not $script:launchProcess.HasExited) { return }

    $timer.Stop()
    $exitCode = $script:launchProcess.ExitCode
    $script:launchProcess.Dispose()
    $script:launchProcess = $null
    $status.Text = if ($exitCode -eq 0) { 'Game closed.' } else { "Game or proxy exited with code $exitCode." }
    $gameBox.Enabled = $browseButton.Enabled = $serverBox.Enabled = $playButton.Enabled = $true
})

$playButton.Add_Click({
    try {
        $gamePath = $gameBox.Text.Trim().Trim('"')
        if (-not $gamePath -or -not (Test-Path -LiteralPath $gamePath -PathType Leaf) -or
            [IO.Path]::GetExtension($gamePath) -ne '.exe') {
            $status.Text = 'Choose the Zenith game executable.'
            $gameBox.Focus() | Out-Null
            return
        }
        $gamePath = (Get-Item -LiteralPath $gamePath).FullName

        $address = $serverBox.Text.Trim()
        if ($address -notmatch '\A(?<hostname>[a-z0-9.-]+)(?::(?<port>[0-9]{1,5}))?\z' -or
            [Uri]::CheckHostName($Matches.hostname) -notin @('Dns', 'IPv4')) {
            $status.Text = 'Enter a hostname or IPv4 address, with an optional port.'
            $serverBox.Focus() | Out-Null
            return
        }
        $serverHost = $Matches.hostname
        $httpsPort = if ($Matches.port) { [int]$Matches.port } else { 443 }
        if ($httpsPort -lt 1 -or $httpsPort -gt 65535) {
            $status.Text = 'Enter a port between 1 and 65535.'
            $serverBox.Focus() | Out-Null
            return
        }

        $node = Get-Command node.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $node) {
            $status.Text = 'Install Node.js and reopen the launcher.'
            return
        }
        if (-not (Test-Path -LiteralPath $proxyPath -PathType Leaf)) {
            $status.Text = 'The launcher is missing launch-local-client.mjs.'
            return
        }

        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $node.Source
        $startInfo.Arguments = '"{0}" "{1}"' -f $proxyPath, $gamePath
        $startInfo.WorkingDirectory = Split-Path $proxyPath -Parent
        $startInfo.UseShellExecute = $false
        $startInfo.CreateNoWindow = $true
        $startInfo.EnvironmentVariables['ZENITH_LOCAL_HOST'] = $serverHost
        $startInfo.EnvironmentVariables['ZENITH_LOCAL_HTTPS_PORT'] = [string]$httpsPort
        $script:launchProcess = [System.Diagnostics.Process]::Start($startInfo)
    } catch {
        [System.Windows.Forms.MessageBox]::Show($form, $_.Exception.Message, 'Could not start Zenith', 'OK', 'Error') | Out-Null
        return
    }

    $gameBox.Enabled = $browseButton.Enabled = $serverBox.Enabled = $playButton.Enabled = $false
    $status.Text = 'Game running.'
    $timer.Start()
    try {
        [IO.Directory]::CreateDirectory((Split-Path $settingsPath -Parent)) | Out-Null
        @{ game = $gamePath; server = $address } | ConvertTo-Json | Set-Content -LiteralPath $settingsPath -Encoding UTF8
    } catch {
        $status.Text = 'Game running. Could not save launcher settings.'
    }
})

try {
    [void]$form.ShowDialog()
} finally {
    $timer.Dispose()
    if ($script:launchProcess) { $script:launchProcess.Dispose() }
    $form.Dispose()
}
