using System;
using System.IO;
using System.Text;
using ScreenDict.Core;

namespace ScreenDict.Bench
{
    /// <summary>
    /// Offline checks for the pure startup policy (approval marker, Run-key reconciliation,
    /// command-line quoting, data-directory resolution) and the runAtStartup settings key.
    /// </summary>
    internal static class StartupPolicyChecks
    {
        internal static void Run(BenchResult result)
        {
            Approval(result);
            Reconcile(result);
            CommandLine(result);
            DataDir(result);
            Settings(result);
        }

        private static void Approval(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/startup_policy/approval", delegate
            {
                if (StartupPolicy.ParseApproval(null) != StartupApproval.Unspecified)
                    return "null was not Unspecified";
                if (StartupPolicy.ParseApproval("enabled") != StartupApproval.Unknown)
                    return "non-byte[] was not Unknown";
                if (StartupPolicy.ParseApproval(new byte[11]) != StartupApproval.Unknown)
                    return "11-byte marker was not Unknown";

                if (StartupPolicy.ParseApproval(Marker(2)) != StartupApproval.Enabled)
                    return "state 2 was not Enabled";
                if (StartupPolicy.ParseApproval(Marker(6)) != StartupApproval.Enabled)
                    return "state 6 was not Enabled";
                if (StartupPolicy.ParseApproval(Marker(3)) != StartupApproval.Disabled)
                    return "state 3 was not Disabled";
                if (StartupPolicy.ParseApproval(Marker(7)) != StartupApproval.Disabled)
                    return "state 7 was not Disabled";

                foreach (var state in new uint[] { 0, 1, 4, 5, 8, 99, uint.MaxValue })
                {
                    if (StartupPolicy.ParseApproval(Marker(state)) != StartupApproval.Unknown)
                        return "state " + state + " was not Unknown";
                }

                // Only the first dword carries the state; the trailing bytes are ignored.
                var marker = Marker(2);
                if (StartupPolicy.ParseApproval(marker) != StartupApproval.Enabled)
                    return "trailing bytes changed the state";
                return null;
            });
        }

        // Little-endian dword in bytes 0..3, filler in the rest.
        private static byte[] Marker(uint state)
        {
            var bytes = new byte[16];
            bytes[0] = (byte)(state & 0xFF);
            bytes[1] = (byte)((state >> 8) & 0xFF);
            bytes[2] = (byte)((state >> 16) & 0xFF);
            bytes[3] = (byte)((state >> 24) & 0xFF);
            for (var i = 4; i < bytes.Length; i++) bytes[i] = 0xDE;
            return bytes;
        }

        private static void Reconcile(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/startup_policy/reconcile", delegate
            {
                const string expected = "\"C:\\App\\ScreenDict.exe\"";
                const string stale = "\"D:\\Old\\ScreenDict.exe\"";

                if (StartupPolicy.Reconcile(false, true, stale, expected, StartupApproval.Unknown) != StartupAction.Keep)
                    return "not requested did not keep the existing entry";
                if (StartupPolicy.Reconcile(false, false, null, expected, StartupApproval.Unspecified) != StartupAction.Keep)
                    return "not requested without a Run key did not keep";
                if (StartupPolicy.Reconcile(true, false, null, expected, StartupApproval.Unspecified) != StartupAction.ClearSetting)
                    return "missing Run key did not clear the setting";
                if (StartupPolicy.Reconcile(true, true, expected, expected, StartupApproval.Disabled) != StartupAction.ClearSetting)
                    return "disabled approval did not clear the setting";
                if (StartupPolicy.Reconcile(true, true, expected, expected, StartupApproval.Unknown) != StartupAction.ReportUnknown)
                    return "unknown approval did not report";
                if (StartupPolicy.Reconcile(true, true, "   ", expected, StartupApproval.Enabled) != StartupAction.RepairCommand)
                    return "blank command was not repaired";
                if (StartupPolicy.Reconcile(true, true, null, expected, StartupApproval.Unspecified) != StartupAction.RepairCommand)
                    return "null command was not repaired";
                if (StartupPolicy.Reconcile(true, true, expected, expected, StartupApproval.Enabled) != StartupAction.Keep)
                    return "matching command was not kept";
                if (StartupPolicy.Reconcile(true, true, expected.ToUpperInvariant(), expected, StartupApproval.Enabled) != StartupAction.Keep)
                    return "command comparison was case sensitive";
                if (StartupPolicy.Reconcile(true, true, stale, expected, StartupApproval.Enabled) != StartupAction.RepairCommand)
                    return "stale command was not repaired";
                if (StartupPolicy.Reconcile(true, true, expected + " --minimized", expected, StartupApproval.Enabled) != StartupAction.RepairCommand)
                    return "extra arguments were not repaired";
                if (StartupPolicy.Reconcile(true, true, "C:\\App\\ScreenDict.exe", expected, StartupApproval.Enabled) != StartupAction.RepairCommand)
                    return "an unquoted command was not repaired";
                return null;
            });
        }

        private static void CommandLine(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/startup_policy/command_line", delegate
            {
                const string exe = "C:\\Program Files\\ScreenDict\\ScreenDict.exe";
                const string quoted = "\"C:\\Program Files\\ScreenDict\\ScreenDict.exe\"";

                if (StartupPolicy.BuildCommand(exe, null) != quoted)
                    return "omitted data dir changed the command";
                if (StartupPolicy.BuildCommand(exe, "") != quoted)
                    return "empty data dir changed the command";
                if (StartupPolicy.BuildCommand(exe, "   ") != quoted)
                    return "blank data dir changed the command";

                var withDir = quoted + " --data-dir \"D:\\Data Dir\"";
                if (StartupPolicy.BuildCommand(exe, "D:\\Data Dir") != withDir)
                    return "data dir command=" + StartupPolicy.BuildCommand(exe, "D:\\Data Dir");

                if (StartupPolicy.QuoteArg(null) != "\"\"") return "null arg";
                if (StartupPolicy.QuoteArg("") != "\"\"") return "empty arg";
                if (StartupPolicy.QuoteArg("plain") != "\"plain\"") return "plain arg";
                if (StartupPolicy.QuoteArg(exe) != quoted) return "spaced path";

                var twoBackslashes = new string('\\', 2);
                if (StartupPolicy.QuoteArg("D:\\") != "\"D:" + twoBackslashes + "\"")
                    return "drive root=" + StartupPolicy.QuoteArg("D:\\");
                if (StartupPolicy.QuoteArg("C:\\dir\\") != "\"C:\\dir" + twoBackslashes + "\"")
                    return "trailing backslash=" + StartupPolicy.QuoteArg("C:\\dir\\");
                if (StartupPolicy.QuoteArg("a\"b") != "\"a" + new string('\\', 1) + "\"b\"")
                    return "embedded quote=" + StartupPolicy.QuoteArg("a\"b");
                if (StartupPolicy.QuoteArg("a\\\"b") != "\"a" + new string('\\', 3) + "\"b\"")
                    return "backslashes before quote=" + StartupPolicy.QuoteArg("a\\\"b");
                return null;
            });
        }

        private static void DataDir(BenchResult result)
        {
            OfflineCommand.Case(result, "offline/startup_policy/data_dir", delegate
            {
                if (StartupPolicy.ResolveStartupDataDir(null, "C:\\Default") != null)
                    return "null explicit dir was kept";
                if (StartupPolicy.ResolveStartupDataDir("", "C:\\Default") != null)
                    return "empty explicit dir was kept";
                if (StartupPolicy.ResolveStartupDataDir("   ", "C:\\Default") != null)
                    return "blank explicit dir was kept";
                if (StartupPolicy.ResolveStartupDataDir("C:\\Default", "C:\\Default") != null)
                    return "same dir was kept";
                if (StartupPolicy.ResolveStartupDataDir("c:\\DEFAULT\\", "C:\\Default") != null)
                    return "case/trailing-slash variant was kept";
                if (StartupPolicy.ResolveStartupDataDir("C:\\Other", "C:\\Default") != "C:\\Other")
                    return "custom dir was not normalized";
                if (StartupPolicy.ResolveStartupDataDir("C:\\Other\\", "C:\\Default") != "C:\\Other")
                    return "custom dir kept a trailing slash";
                if (StartupPolicy.ResolveStartupDataDir("C:\\Other", null) != "C:\\Other")
                    return "custom dir without a default was lost";
                if (StartupPolicy.ResolveStartupDataDir("D:\\", "D:\\Default") != "D:\\")
                    return "drive root lost its separator";
                if (StartupPolicy.ResolveStartupDataDir("C:\\bad|dir", "C:\\Default") != null)
                    return "invalid path was baked into the command";

                var relative = StartupPolicy.ResolveStartupDataDir("wave2-relative-data", "C:\\Default");
                if (relative == null || !Path.IsPathRooted(relative) ||
                    !relative.EndsWith("wave2-relative-data", StringComparison.OrdinalIgnoreCase))
                    return "relative dir was not made absolute: " + relative;
                return null;
            });
        }

        private static void Settings(BenchResult result)
        {
            using (var temp = new TempWorkspace())
            {
                var root = temp.Create("startup-settings");

                OfflineCommand.Case(result, "offline/startup_policy/settings_defaults", delegate
                {
                    var path = Path.Combine(root, "settings-defaults.json");
                    Write(path, "{\"version\":1}");
                    if (new SettingsFile(path).Load().RunAtStartup)
                        return "missing runAtStartup was not false";
                    Write(path, "{\"version\":1,\"runAtStartup\":null}");
                    if (new SettingsFile(path).Load().RunAtStartup)
                        return "null runAtStartup was not false";
                    return null;
                });

                OfflineCommand.Case(result, "offline/startup_policy/settings_roundtrip", delegate
                {
                    var path = Path.Combine(root, "settings-roundtrip.json");
                    var file = new SettingsFile(path);
                    foreach (var value in new[] { true, false })
                    {
                        file.Save(new AppSettings { RunAtStartup = value });
                        var text = File.ReadAllText(path);
                        if (text.IndexOf("\"version\":1", StringComparison.Ordinal) < 0)
                            return "saved schema version is not 1: " + text;
                        var literal = "\"runAtStartup\":" + (value ? "true" : "false");
                        if (text.IndexOf(literal, StringComparison.Ordinal) < 0)
                            return "runAtStartup " + value + " was not written";
                        if (new SettingsFile(path).Load().RunAtStartup != value)
                            return "runAtStartup " + value + " did not roundtrip";
                    }
                    return null;
                });

                OfflineCommand.Case(result, "offline/startup_policy/settings_malformed", delegate
                {
                    var path = Path.Combine(root, "settings-malformed.json");

                    // A non-boolean string is rejected before SettingsFile can validate: Convert
                    // throws, and the file is never rewritten. Mirrors OfflineCommand's settings check.
                    var malformed = "{\"version\":1,\"runAtStartup\":\"yes\"}";
                    Write(path, malformed);
                    var threw = false;
                    try
                    {
                        new SettingsFile(path).Load();
                    }
                    catch (FormatException)
                    {
                        threw = true;
                    }
                    catch (InvalidDataException)
                    {
                        threw = true;
                    }
                    if (!threw) return "malformed runAtStartup was accepted";
                    if (File.ReadAllText(path) != malformed)
                        return "a failed load rewrote settings.json";

                    // Numeric values keep their Convert.ToBoolean meaning, like every other
                    // boolean key that shares JsonValues.GetBool.
                    Write(path, "{\"version\":1,\"runAtStartup\":123}");
                    if (!new SettingsFile(path).Load().RunAtStartup)
                        return "numeric runAtStartup lost its Convert meaning";
                    return null;
                });
            }
        }

        private static void Write(string path, string text)
        {
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
    }
}