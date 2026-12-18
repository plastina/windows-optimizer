namespace WindowsOptimizer.Core;

/// <summary>Settings of the Media Player app from the Microsoft Store (package Microsoft.ZuneMusic).</summary>
public static class MediaPlayerTweaks
{
    private const string ManualSteps =
        "You can do it yourself in Media Player: Settings > Privacy > \"Remember recent media\".";

    /// <summary>
    /// The app keeps this setting in its private settings.dat, so the switch is flipped in its own Settings page.
    /// It can't be read without opening the app, so this is an action with no status.
    /// </summary>
    public static ITweak RecentMediaOff(TweakContext c) => new DelegateTweak(
        c, "media-player-recent-off", "Stop Media Player from remembering recent media",
        "Opens the Media Player app and turns off \"Remember recent media\" in its settings. Your media files are not touched.",
        TweakCategory.Privacy, RiskLevel.Low,
        status: () => TweakStatus.Unknown,
        apply: () => Describe(c.Runner.RunPowerShell(Script, timeoutMs: 90_000)),
        available: () => Directory.Exists(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Packages\Microsoft.ZuneMusic_8wekyb3d8bbwe")),
        preview: () => new[] { new PreviewLine("Remember recent media", "(read when it runs)", "off", "Media Player > Settings > Privacy") })
    {
        Warning = "Media Player opens for a few seconds; don't use it until this finishes. To go back, turn on \"Remember recent media\" in Media Player's settings.",
        UnavailableReason = "The Media Player app isn't installed.",
    };

    private static TweakResult Describe(CommandResult result)
    {
        var lines = result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        bool Has(string line) => lines.Contains(line, StringComparer.Ordinal);

        if (Has("MISSING"))
            return TweakResult.Fail("This version of Media Player doesn't have the \"Remember recent media\" option. Update the app in the Microsoft Store and try again.");
        if (!result.Success || !(Has("CHANGED") || Has("ALREADY")))
            return TweakResult.Fail("Could not change the setting in Media Player. " + ManualSteps);

        var message = Has("CHANGED") ? "\"Remember recent media\" turned off." : "\"Remember recent media\" was already off.";
        if (Has("LEFTOVER")) message += " Media Player's Home still shows a recent media list; nothing was removed from it.";
        return TweakResult.Ok(message);
    }

    // Prints only the words that Describe looks for, never names from the screen: those can be media titles.
    // The switch has no automation id, so it is found by its label, which Windows reads in the user's language
    // from the app's own resources. No label means the app is too old to have the option.
    private const string Script = """
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
        Add-Type -Namespace Native -Name Shlwapi -MemberDefinition '[DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] public static extern int SHLoadIndirectString(string source, System.Text.StringBuilder output, int size, System.IntPtr reserved);'

        $package = Get-AppxPackage -Name Microsoft.ZuneMusic | Select-Object -First 1
        if (-not $package) { exit 1 }

        function Get-Label($key) {
            $text = New-Object System.Text.StringBuilder 512
            $source = "@{$($package.PackageFullName)?ms-resource://Microsoft.ZuneMusic/Resources/$key}"
            if ([Native.Shlwapi]::SHLoadIndirectString($source, $text, $text.Capacity, [IntPtr]::Zero) -eq 0) { $text.ToString() }
        }

        $label = Get-Label 'SettingsRememberRecentMedia/Header'
        if (-not $label) { 'MISSING'; exit 0 }

        $element = [System.Windows.Automation.AutomationElement]
        function Find($parent, $property, $value, $scope = 'Descendants') {
            $parent.FindFirst($scope, (New-Object System.Windows.Automation.PropertyCondition($property, $value)))
        }
        function Wait-For([scriptblock]$probe, $seconds = 15) {
            $limit = (Get-Date).AddSeconds($seconds)
            do {
                # Elements can vanish while the page is loading; that is a reason to look again, not to stop.
                try { $found = & $probe } catch { $found = $null }
                if ($found) { return $found }
                Start-Sleep -Milliseconds 300
            } while ((Get-Date) -lt $limit)
        }
        function Find-PlayerWindow {
            $frames = New-Object System.Windows.Automation.PropertyCondition($element::ClassNameProperty, 'ApplicationFrameWindow')
            foreach ($frame in $element::RootElement.FindAll('Children', $frames)) {
                if ((Find $frame $element::AutomationIdProperty 'SettingsItem') -and
                    (Find $frame $element::AutomationIdProperty 'musicLibraryNavigationViewItem')) { return $frame }
            }
        }
        function Open-Page($id) {
            (Find $window $element::AutomationIdProperty $id).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        }
        function Find-Switch {
            $cards = New-Object System.Windows.Automation.AndCondition(
                (New-Object System.Windows.Automation.PropertyCondition($element::NameProperty, $label)),
                (New-Object System.Windows.Automation.PropertyCondition($element::ClassNameProperty, 'SettingsCard')))
            $card = $window.FindFirst('Descendants', $cards)
            if ($card) { Find $card $element::ClassNameProperty 'ToggleSwitch' }
        }

        $wasRunning = [bool](Get-Process -Name Microsoft.Media.Player -ErrorAction SilentlyContinue)
        Start-Process 'ms-media-player:'
        $window = Wait-For { Find-PlayerWindow }
        if (-not $window) { exit 1 }

        try {
            Open-Page 'SettingsItem'
            $toggleSwitch = Wait-For { Find-Switch }
            if (-not $toggleSwitch) { exit 1 }

            $toggle = $toggleSwitch.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ($toggle.Current.ToggleState -eq 'Off') { $outcome = 'ALREADY' }
            else {
                $toggle.Toggle()
                if (-not (Wait-For { $toggle.Current.ToggleState -eq 'Off' } 5)) { exit 1 }
                $outcome = 'CHANGED'
            }
            $outcome

            # The setting is done at this point; a problem checking Home must not turn it into a failure.
            try {
                Open-Page 'homeNavigationViewItem'
                $title = Get-Label 'RecentMediaTitle/Text'
                if ($title -and (Wait-For { Find $window $element::AutomationIdProperty 'HomePageHeader' } 5)) {
                    Start-Sleep -Seconds 1
                    $page = Find $window $element::AutomationIdProperty 'frame'
                    if (Find $page $element::NameProperty $title) { 'LEFTOVER' }
                }
            } catch { }
        } finally {
            # Leave the app open if the user already had it open.
            if (-not $wasRunning) {
                try { $window.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern).Close() } catch { }
            }
        }
        exit 0
        """;
}
