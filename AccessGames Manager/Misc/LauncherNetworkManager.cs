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
        /// Resolves the Ubisoft Game Launcher folder containing UplayWebCore.exe.
        /// Checks the configured path first, then Windows Registry, then common default folders.
        /// </summary>
        public static string ResolveUbisoftFolder(string configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) &&
                File.Exists(Path.Combine(configuredPath, "UplayWebCore.exe")))
            {
                return configuredPath;
            }

            (RegistryKey Root, string SubKey)[] registryLocations =
            {
                (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Ubisoft\Ubisoft Game Launcher"),
                (Registry.LocalMachine, @"SOFTWARE\Ubisoft\Ubisoft Game Launcher"),
                (Registry.CurrentUser, @"SOFTWARE\Ubisoft\Ubisoft Game Launcher")
            };

            foreach (var (root, subKey) in registryLocations)
            {
                try
                {
                    using var key = root.OpenSubKey(subKey);
                    if (key?.GetValue("InstallDir") is string installDir &&
                        !string.IsNullOrWhiteSpace(installDir) &&
                        File.Exists(Path.Combine(installDir, "UplayWebCore.exe")))
                    {
                        return installDir;
                    }
                }
                catch
                {
                    // Ignore unreadable registry keys and continue fallback chain
                }
            }

            string[] fallbackPaths =
            {
                @"C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher",
                @"C:\Program Files\Ubisoft\Ubisoft Game Launcher",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ubisoft Game Launcher")
            };

            foreach (var path in fallbackPaths)
            {
                if (File.Exists(Path.Combine(path, "UplayWebCore.exe")))
                    return path;
            }

            return configuredPath;
        }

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
            string exe = Path.Combine(folderPath, "EpicGamesLauncher.exe");
            BlockExecutables(RuleEpic, exe);
        }

        public static void BlockEA(string folderPath)
        {
            string exe = Path.Combine(folderPath, "EADesktop.exe");
            BlockExecutables(RuleEA, exe);
        }

        public static bool CheckUbisoftFound(string folderPath)
        {
            string resolved = ResolveUbisoftFolder(folderPath);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(Path.Combine(resolved, "UplayWebCore.exe"));
        }

        public static bool CheckEpicFound(string folderPath)
        {
            return File.Exists(Path.Combine(folderPath, "EpicGamesLauncher.exe"));
        }

        public static bool CheckEAFound(string folderPath)
        {
            return File.Exists(Path.Combine(folderPath, "EADesktop.exe"));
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
