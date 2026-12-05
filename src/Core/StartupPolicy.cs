using System;
using System.IO;
using System.Text;

namespace ScreenDict.Core
{
    /// <summary>State of the approval marker stored next to a Run-key startup entry.</summary>
    internal enum StartupApproval
    {
        Unspecified,
        Enabled,
        Disabled,
        Unknown
    }

    internal enum StartupAction
    {
        Keep,
        RepairCommand,
        ClearSetting,
        ReportUnknown
    }

    /// <summary>
    /// Pure startup-entry policy: approval marker parsing, Run-key reconciliation and
    /// command-line quoting. Registry access stays in the UI layer so this stays testable offline.
    /// </summary>
    internal static class StartupPolicy
    {
        // Approval dword values written by the registry approval state (2 and 6 mean enabled,
        // 3 and 7 mean disabled; the trailing FILETIME bytes are irrelevant here).
        private const uint ApprovalEnabled = 2;
        private const uint ApprovalEnabledAlt = 6;
        private const uint ApprovalDisabled = 3;
        private const uint ApprovalDisabledAlt = 7;

        private const int ApprovalMinimumBytes = 12;

        internal static StartupApproval ParseApproval(object value)
        {
            if (value == null) return StartupApproval.Unspecified;

            var bytes = value as byte[];
            if (bytes == null || bytes.Length < ApprovalMinimumBytes) return StartupApproval.Unknown;

            // First dword is little-endian regardless of host endianness.
            var state = (uint)(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16) | (bytes[3] << 24));
            if (state == ApprovalEnabled || state == ApprovalEnabledAlt) return StartupApproval.Enabled;
            if (state == ApprovalDisabled || state == ApprovalDisabledAlt) return StartupApproval.Disabled;
            return StartupApproval.Unknown;
        }

        internal static StartupAction Reconcile(
            bool requested,
            bool runExists,
            string currentCommand,
            string expectedCommand,
            StartupApproval approval)
        {
            if (!requested) return StartupAction.Keep;
            if (!runExists || approval == StartupApproval.Disabled) return StartupAction.ClearSetting;
            if (approval == StartupApproval.Unknown) return StartupAction.ReportUnknown;

            if (string.IsNullOrWhiteSpace(currentCommand)) return StartupAction.RepairCommand;
            return string.Equals(currentCommand, expectedCommand, StringComparison.OrdinalIgnoreCase)
                ? StartupAction.Keep
                : StartupAction.RepairCommand;
        }

        internal static string BuildCommand(string exePath, string startupDataDir)
        {
            var command = QuoteArg(exePath);
            if (string.IsNullOrWhiteSpace(startupDataDir)) return command;
            return command + " --data-dir " + QuoteArg(startupDataDir);
        }

        /// <summary>Quotes one argv element using CommandLineToArgvW rules.</summary>
        internal static string QuoteArg(string value)
        {
            var text = value ?? "";
            var sb = new StringBuilder(text.Length + 2);
            sb.Append('"');

            var backslashes = 0;
            foreach (var ch in text)
            {
                if (ch == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (ch == '"')
                {
                    // Backslashes before a quote are doubled, and the quote itself is escaped.
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }

                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }

            // Trailing backslashes are doubled so they do not escape the closing quote.
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        /// <summary>
        /// Returns the normalized data directory when it differs from the default one, otherwise
        /// null. The startup command then only carries --data-dir when it actually changes behaviour.
        /// </summary>
        internal static string ResolveStartupDataDir(string explicitDataDir, string defaultDataDir)
        {
            if (string.IsNullOrWhiteSpace(explicitDataDir)) return null;

            string explicitFull;
            try
            {
                explicitFull = NormalizeDir(explicitDataDir);
            }
            catch (Exception)
            {
                // An unusable path must not be baked into the startup command.
                return null;
            }

            if (string.IsNullOrWhiteSpace(defaultDataDir)) return explicitFull;

            string defaultFull;
            try
            {
                defaultFull = NormalizeDir(defaultDataDir);
            }
            catch (Exception)
            {
                return explicitFull;
            }

            return string.Equals(explicitFull, defaultFull, StringComparison.OrdinalIgnoreCase)
                ? null
                : explicitFull;
        }

        private static string NormalizeDir(string path)
        {
            var full = Path.GetFullPath(path);
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (trimmed.Length == 0) return full;
            // Keep the separator on a drive root (for example "C:\"), drop it elsewhere.
            if (trimmed.Length == 2 && trimmed[1] == ':') return full;
            return trimmed;
        }
    }
}