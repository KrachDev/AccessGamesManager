using System;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace AccessGamesManager.Misc
{
    public readonly record struct NetshResult(bool Success, int ExitCode, string Output, string Error);

    public static class LauncherNetworkManager
    {
        private static readonly string[] UbisoftProcessNames =
        {
            "UbisoftGameLauncher",
            "UbisoftGameLauncher64",
            "Uplay",
            "UplayWebCore",
            "upc"
        };

        private static NetshResult RunNetsh(string args)
        {
            try
            {
                var psi = new ProcessStartInfo("netsh", args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null)
                    return new NetshResult(false, -1, string.Empty, "Failed to start netsh.");

                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                p.WaitForExit();
                Task.WaitAll(outTask, errTask);

                string stdout = outTask.Result.Trim();
                string stderr = errTask.Result.Trim();
                return new NetshResult(p.ExitCode == 0, p.ExitCode, stdout, stderr);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Netsh error: {ex.Message}");
                return new NetshResult(false, -1, string.Empty, ex.Message);
            }
        }

        public static bool IsRuleActive(string ruleName)
        {
            var result = RunNetsh($"advfirewall firewall show rule name=\"{ruleName}\"");
            return result.Success && result.Output.Contains(ruleName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Checks Windows Firewall enabled state via registry (locale-independent).
        /// Returns true if at least one standard/public/domain profile has EnableFirewall = 1.
        /// </summary>
        public static bool IsWindowsFirewallEnabled()
        {
            const string baseKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy";
            string[] profiles = { "DomainProfile", "StandardProfile", "PublicProfile" };

            try
            {
                foreach (var profile in profiles)
                {
                    using var key = Registry.LocalMachine.OpenSubKey($@"{baseKey}\{profile}");
                    if (key?.GetValue("EnableFirewall") is int enabled && enabled != 0)
                        return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Firewall status check error: {ex.Message}");
                return false;
            }
        }

        public static void BlockExecutables(string ruleName, params string[] exePaths)
        {
            // First delete existing rule
            RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");

            foreach (var exePath in exePaths)
            {
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    RunNetsh($"advfirewall firewall add rule name=\"{ruleName}\" dir=out action=block program=\"{exePath}\" enable=yes");
                }
            }
        }

        public static (bool Success, string Error) UnblockRule(string ruleName)
        {
            var result = RunNetsh($"advfirewall firewall delete rule name=\"{ruleName}\"");
            if (result.Success || !IsRuleActive(ruleName))
                return (true, string.Empty);

            string err = !string.IsNullOrWhiteSpace(result.Error) ? result.Error : result.Output;
            return (false, string.IsNullOrWhiteSpace(err) ? $"netsh exited with code {result.ExitCode}" : err);
        }

        // Specific Launchers
        public const string RuleUbisoft = "AGM_Block_Ubisoft";
        public const string RuleEpic = "AGM_Block_Epic";
        public const string RuleEA = "AGM_Block_EA";

        public static bool IsUbisoftBlocked() => IsRuleActive(RuleUbisoft);
        public static bool IsEpicBlocked() => IsRuleActive(RuleEpic);
        public static bool IsEABlocked() => IsRuleActive(RuleEA);

        /// <summary>
        /// Resolves a launcher folder containing <paramref name="exeName"/> using:
        /// 1. Configured path (and optional relative subfolders)
        /// 2. Direct registry key/value pairs
        /// 3. Windows Uninstall registry entries matching any name in <paramref name="uninstallKeywords"/>
        /// 4. URL protocol handler command in HKEY_CLASSES_ROOT
        /// 5. Common default installation directories
        /// </summary>
        private static string ResolveLauncherFolder(
            string configuredPath,
            string exeName,
            string[] relativeSubfolders,
            (RegistryKey Root, string SubKey, string[] ValueNames)[] registryLocations,
            string[] uninstallKeywords,
            string[] protocolNames,
            string[] fallbackPaths)
        {
            string? TryCandidate(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return null;
                string cleaned = raw.Trim().Trim('"');

                // Strip command arguments if a shell command string slipped through
                int exeIdx = cleaned.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx >= 0)
                    cleaned = cleaned.Substring(0, exeIdx + 4).Trim('"');

                if (File.Exists(cleaned) && string.Equals(Path.GetFileName(cleaned), exeName, StringComparison.OrdinalIgnoreCase))
                    return Path.GetDirectoryName(cleaned);

                string dir = File.Exists(cleaned) ? (Path.GetDirectoryName(cleaned) ?? "") : cleaned;
                if (string.IsNullOrWhiteSpace(dir)) return null;

                // Strip trailing slash for clean checks
                dir = dir.TrimEnd('\\', '/');

                if (File.Exists(Path.Combine(dir, exeName)))
                    return dir;

                foreach (var rel in relativeSubfolders)
                {
                    string nested = Path.Combine(dir, rel);
                    if (File.Exists(Path.Combine(nested, exeName)))
                        return nested;
                }

                return null;
            }

            // 1. Configured path
            var found = TryCandidate(configuredPath);
            if (found != null) return found;

            // 2. Direct registry keys
            foreach (var (root, subKey, valueNames) in registryLocations)
            {
                try
                {
                    using var key = root.OpenSubKey(subKey);
                    if (key == null) continue;
                    foreach (var valueName in valueNames)
                    {
                        if (key.GetValue(valueName) is string val)
                        {
                            found = TryCandidate(val);
                            if (found != null) return found;
                        }
                    }
                }
                catch { /* ignore unreadable keys */ }
            }

            // 3. Uninstall registry entries
            (RegistryKey Root, string SubKey)[] uninstallRoots =
            {
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
            };

            foreach (var (root, subKey) in uninstallRoots)
            {
                try
                {
                    using var parent = root.OpenSubKey(subKey);
                    if (parent == null) continue;
                    foreach (var childName in parent.GetSubKeyNames())
                    {
                        try
                        {
                            using var child = parent.OpenSubKey(childName);
                            if (child?.GetValue("DisplayName") is not string displayName) continue;

                            bool matches = false;
                            foreach (var kw in uninstallKeywords)
                            {
                                if (displayName.Contains(kw, StringComparison.OrdinalIgnoreCase))
                                {
                                    matches = true;
                                    break;
                                }
                            }
                            if (!matches) continue;

                            foreach (var valName in new[] { "InstallLocation", "DisplayIcon", "UninstallString" })
                            {
                                if (child.GetValue(valName) is string rawVal)
                                {
                                    // Strip trailing ",0" icon index from DisplayIcon
                                    int comma = rawVal.LastIndexOf(',');
                                    if (valName == "DisplayIcon" && comma > 0)
                                        rawVal = rawVal.Substring(0, comma);

                                    found = TryCandidate(rawVal);
                                    if (found != null) return found;
                                }
                            }
                        }
                        catch { /* skip unreadable child */ }
                    }
                }
                catch { /* ignore unreadable root */ }
            }

            // 4. URL protocol handlers (HKCR\<proto>\shell\open\command)
            foreach (var proto in protocolNames)
            {
                try
                {
                    using var key = Registry.ClassesRoot.OpenSubKey($@"{proto}\shell\open\command");
                    if (key?.GetValue(null) is string cmd)
                    {
                        found = TryCandidate(cmd);
                        if (found != null) return found;
                    }
                }
                catch { /* ignore */ }
            }

            // 5. Common default directories
            foreach (var path in fallbackPaths)
            {
                found = TryCandidate(path);
                if (found != null) return found;
            }

            return configuredPath;
        }

        /// <summary>
        /// Resolves the Ubisoft Game Launcher folder containing UplayWebCore.exe.
        /// Checks configured path, Windows Registry (InstallDir, Uninstall, protocol), and default folders.
        /// </summary>
        public static string ResolveUbisoftFolder(string configuredPath) =>
            ResolveLauncherFolder(
                configuredPath,
                "UplayWebCore.exe",
                Array.Empty<string>(),
                new[]
                {
                    (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Ubisoft\Ubisoft Game Launcher", new[] { "InstallDir" }),
                    (Registry.LocalMachine, @"SOFTWARE\Ubisoft\Ubisoft Game Launcher", new[] { "InstallDir" }),
                    (Registry.CurrentUser, @"SOFTWARE\Ubisoft\Ubisoft Game Launcher", new[] { "InstallDir" })
                },
                new[] { "Ubisoft Connect", "Uplay" },
                new[] { "uplay" },
                new[]
                {
                    @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher",
                    @"C:\Program Files\Ubisoft\Ubisoft Game Launcher",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ubisoft Game Launcher")
                });

        /// <summary>
        /// Resolves the Epic Games Launcher folder containing EpicGamesLauncher.exe.
        /// Checks configured path, Windows Registry (Epic keys, Uninstall, protocol), and default folders.
        /// </summary>
        public static string ResolveEpicFolder(string configuredPath) =>
            ResolveLauncherFolder(
                configuredPath,
                "EpicGamesLauncher.exe",
                new[]
                {
                    @"Launcher\Portal\Binaries\Win64",
                    @"Launcher\Portal\Binaries\Win32",
                    @"Portal\Binaries\Win64",
                    @"Portal\Binaries\Win32"
                },
                new[]
                {
                    (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher", new[] { "InstallLocation", "AppDataPath" }),
                    (Registry.LocalMachine, @"SOFTWARE\Epic Games\EpicGamesLauncher", new[] { "InstallLocation", "AppDataPath" }),
                    (Registry.CurrentUser, @"SOFTWARE\Epic Games\EpicGamesLauncher", new[] { "InstallLocation" }),
                    (Registry.CurrentUser, @"SOFTWARE\Epic Games\EOS", new[] { "InstallLocation", "ModSdkCommand" })
                },
                new[] { "Epic Games Launcher" },
                new[] { "com.epicgames.launcher" },
                new[]
                {
                    @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64",
                    @"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win64",
                    @"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win32",
                    @"C:\Program Files\Epic Games\Launcher\Portal\Binaries\Win32"
                });

        /// <summary>
        /// Resolves the EA Desktop folder containing EADesktop.exe.
        /// Checks configured path, Windows Registry (EA Desktop keys, Uninstall, protocol), and default folders.
        /// </summary>
        public static string ResolveEAFolder(string configuredPath) =>
            ResolveLauncherFolder(
                configuredPath,
                "EADesktop.exe",
                new[] { "EA Desktop" },
                new[]
                {
                    (Registry.LocalMachine, @"SOFTWARE\Electronic Arts\EA Desktop", new[] { "ClientPath", "InstallLocation", "DesktopAppPath" }),
                    (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Electronic Arts\EA Desktop", new[] { "ClientPath", "InstallLocation", "DesktopAppPath" }),
                    (Registry.CurrentUser, @"SOFTWARE\Electronic Arts\EA Desktop", new[] { "ClientPath", "InstallLocation", "DesktopAppPath" })
                },
                new[] { "EA app", "EA Desktop" },
                new[] { "origin2", "ead", "ealink" },
                new[]
                {
                    @"C:\Program Files\Electronic Arts\EA Desktop\EA Desktop",
                    @"C:\Program Files (x86)\Electronic Arts\EA Desktop\EA Desktop",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Electronic Arts", "EA Desktop", "EA Desktop")
                });

        /// <summary>
        /// Closes running Ubisoft launcher processes so active sockets are dropped cleanly
        /// without disabling system-wide network adapters or radios.
        /// </summary>
        public static int TerminateUbisoftProcesses()
        {
            int closedCount = 0;
            foreach (var procName in UbisoftProcessNames)
            {
                Process[] processes;
                try
                {
                    processes = Process.GetProcessesByName(procName);
                }
                catch
                {
                    continue;
                }

                foreach (var proc in processes)
                {
                    using (proc)
                    {
                        try
                        {
                            if (proc.CloseMainWindow() && proc.WaitForExit(2000))
                            {
                                closedCount++;
                                continue;
                            }

                            if (!proc.HasExited)
                            {
                                proc.Kill(entireProcessTree: true);
                                proc.WaitForExit(3000);
                                closedCount++;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Error terminating {procName}: {ex.Message}");
                        }
                    }
                }
            }

            return closedCount;
        }

        public static (bool Success, string Error) BlockUbisoft(string folderPath)
        {
            string resolvedFolder = ResolveUbisoftFolder(folderPath);
            string webcore = Path.Combine(resolvedFolder, "UplayWebCore.exe");

            // Validate exe exists BEFORE removing any existing rule
            if (string.IsNullOrWhiteSpace(resolvedFolder) || !File.Exists(webcore))
                return (false, "UplayWebCore.exe was not found. Check your Ubisoft folder path.");

            // Remove old rules to stay idempotent
            RunNetsh($"advfirewall firewall delete rule name=\"{RuleUbisoft}\"");

            var outResult = RunNetsh($"advfirewall firewall add rule name=\"{RuleUbisoft}\" dir=out action=block program=\"{webcore}\" enable=yes");
            if (!outResult.Success)
            {
                string err = !string.IsNullOrWhiteSpace(outResult.Error) ? outResult.Error : outResult.Output;
                return (false, string.IsNullOrWhiteSpace(err) ? $"Outbound rule failed (code {outResult.ExitCode})" : err);
            }

            var inResult = RunNetsh($"advfirewall firewall add rule name=\"{RuleUbisoft}\" dir=in action=block program=\"{webcore}\" enable=yes");
            if (!inResult.Success)
            {
                string err = !string.IsNullOrWhiteSpace(inResult.Error) ? inResult.Error : inResult.Output;
                return (false, string.IsNullOrWhiteSpace(err) ? $"Inbound rule failed (code {inResult.ExitCode})" : err);
            }

            return (true, string.Empty);
        }

        public static void BlockEpic(string folderPath)
        {
            string resolved = ResolveEpicFolder(folderPath);
            string exe = Path.Combine(resolved, "EpicGamesLauncher.exe");
            BlockExecutables(RuleEpic, exe);
        }

        public static void BlockEA(string folderPath)
        {
            string resolved = ResolveEAFolder(folderPath);
            string exe = Path.Combine(resolved, "EADesktop.exe");
            BlockExecutables(RuleEA, exe);
        }

        public static bool CheckUbisoftFound(string folderPath)
        {
            string resolved = ResolveUbisoftFolder(folderPath);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(Path.Combine(resolved, "UplayWebCore.exe"));
        }

        public static bool CheckEpicFound(string folderPath)
        {
            string resolved = ResolveEpicFolder(folderPath);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(Path.Combine(resolved, "EpicGamesLauncher.exe"));
        }

        public static bool CheckEAFound(string folderPath)
        {
            string resolved = ResolveEAFolder(folderPath);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(Path.Combine(resolved, "EADesktop.exe"));
        }

        public static List<string> GetEnabledNetworkAdapters()
        {
            var list = new List<string>();
            try
            {
                var psi = new ProcessStartInfo("powershell", "-NoProfile -ExecutionPolicy Bypass -Command \"Get-NetAdapter | Where-Object { $_.Status -eq 'Up' } | Select-Object -ExpandProperty Name\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit();
                        foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string name = line.Trim();
                            if (!string.IsNullOrEmpty(name))
                            {
                                list.Add(name);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error getting network adapters: {ex.Message}");
            }
            return list;
        }

        public static void DisableNetworkAdapters(List<string> adapterNames)
        {
            if (adapterNames == null || adapterNames.Count == 0) return;
            
            var escapedNames = new List<string>();
            foreach (var name in adapterNames)
            {
                escapedNames.Add($"'{name.Replace("'", "''")}'");
            }
            string namesJoined = string.Join(",", escapedNames);
            string command = $"Get-NetAdapter | Where-Object {{ $_.Name -in @({namesJoined}) }} | Disable-NetAdapter -Confirm:$false";
            
            try
            {
                var psi = new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    p?.WaitForExit();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error disabling network adapters: {ex.Message}");
            }
        }

        public static void EnableNetworkAdapters(List<string> adapterNames)
        {
            if (adapterNames == null || adapterNames.Count == 0) return;
            
            var escapedNames = new List<string>();
            foreach (var name in adapterNames)
            {
                escapedNames.Add($"'{name.Replace("'", "''")}'");
            }
            string namesJoined = string.Join(",", escapedNames);
            string command = $"Get-NetAdapter | Where-Object {{ $_.Name -in @({namesJoined}) }} | Enable-NetAdapter -Confirm:$false";
            
            try
            {
                var psi = new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var p = Process.Start(psi))
                {
                    p?.WaitForExit();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error enabling network adapters: {ex.Message}");
            }
        }

        public static async Task<List<string>> GetOnRadiosAsync()
        {
            var onRadios = new List<string>();
            try
            {
                var access = await Windows.Devices.Radios.Radio.RequestAccessAsync();
                if (access == Windows.Devices.Radios.RadioAccessStatus.Allowed)
                {
                    var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
                    foreach (var radio in radios)
                    {
                        if (radio.State == Windows.Devices.Radios.RadioState.On)
                        {
                            onRadios.Add(radio.Name);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"GetOnRadiosAsync error: {ex.Message}");
            }
            return onRadios;
        }

        public static async Task SetRadiosStateAsync(List<string> radioNames, bool turnOn)
        {
            try
            {
                var access = await Windows.Devices.Radios.Radio.RequestAccessAsync();
                if (access == Windows.Devices.Radios.RadioAccessStatus.Allowed)
                {
                    var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
                    foreach (var radio in radios)
                    {
                        if (radioNames.Contains(radio.Name))
                        {
                            await radio.SetStateAsync(turnOn ? Windows.Devices.Radios.RadioState.On : Windows.Devices.Radios.RadioState.Off);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"SetRadiosStateAsync error: {ex.Message}");
            }
        }

        public static async Task TurnOffAllRadiosAsync()
        {
            try
            {
                var access = await Windows.Devices.Radios.Radio.RequestAccessAsync();
                if (access == Windows.Devices.Radios.RadioAccessStatus.Allowed)
                {
                    var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
                    foreach (var radio in radios)
                    {
                        await radio.SetStateAsync(Windows.Devices.Radios.RadioState.Off);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"TurnOffAllRadiosAsync error: {ex.Message}");
            }
        }
    }
}
