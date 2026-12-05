using System;
using Microsoft.Win32;
using ScreenDict.Core;

namespace ScreenDict.App
{
    /// <summary>
    /// Raw Run-key value captured before a write, so a rollback can tell an untouched value
    /// from one the user has changed concurrently (for example in Windows Settings).
    /// </summary>
    internal sealed class StartupRunSnapshot
    {
        internal StartupRunSnapshot(bool exists, RegistryValueKind valueKind, object rawValue)
        {
            Exists = exists;
            ValueKind = valueKind;
            RawValue = rawValue;
        }

        internal bool Exists { get; private set; }
        internal RegistryValueKind ValueKind { get; private set; }
        internal object RawValue { get; private set; }
    }

    /// <summary>
    /// User-level "Start at sign-in" adapter. Every method performs blocking registry I/O, so
    /// call it on the storage queue thread rather than the UI thread. The class never touches
    /// the StartupApproved value; that marker belongs to Windows.
    /// </summary>
    internal sealed class StartupRegistration
    {
        internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string ApprovalKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        internal const string ValueName = "ScreenDict";

        private readonly RegistryKey _currentUser;

        /// <summary>
        /// <paramref name="currentUser"/> is the registry root to work under (normally
        /// <see cref="Registry.CurrentUser"/>); the caller keeps ownership of it.
        /// </summary>
        internal StartupRegistration(RegistryKey currentUser)
        {
            if (currentUser == null) throw new ArgumentNullException("currentUser");
            _currentUser = currentUser;
        }

        /// <summary>
        /// Maps the persisted preference and the actual registry state to the action the caller
        /// must take. Missing entries are reported as such; read failures propagate.
        /// </summary>
        internal StartupAction Check(bool requested, string expectedCommand)
        {
            bool runExists;
            string currentCommand;
            ReadRunValue(out runExists, out currentCommand);
            return StartupPolicy.Reconcile(
                requested, runExists, currentCommand, expectedCommand, ReadApproval());
        }

        /// <summary>
        /// True when Windows currently has an enabled startup entry, whatever its command text.
        /// Used to read back the registry after a write that may have failed.
        /// </summary>
        internal bool IsEnabledInRegistry(string expectedCommand)
        {
            var action = Check(true, expectedCommand);
            return action == StartupAction.Keep || action == StartupAction.RepairCommand;
        }

        /// <summary>
        /// Reads the Run value without expanding REG_EXPAND_SZ data. A missing key or value
        /// yields a snapshot with <see cref="StartupRunSnapshot.Exists"/> false.
        /// </summary>
        internal StartupRunSnapshot TryReadRunSnapshot()
        {
            using (var key = _currentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null) return new StartupRunSnapshot(false, RegistryValueKind.Unknown, null);

                object missing = new object();
                object raw = key.GetValue(
                    ValueName, missing, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (ReferenceEquals(raw, missing))
                    return new StartupRunSnapshot(false, RegistryValueKind.Unknown, null);

                return new StartupRunSnapshot(true, key.GetValueKind(ValueName), raw);
            }
        }

        /// <summary>
        /// Restores <paramref name="previous"/> only while the Run value still holds
        /// <paramref name="writtenCommand"/>; a concurrent user edit wins and is left alone.
        /// Returns true when the snapshot was restored.
        /// </summary>
        internal bool RestoreRunSnapshot(StartupRunSnapshot previous, string writtenCommand)
        {
            if (previous == null || string.IsNullOrEmpty(writtenCommand)) return false;

            using (var key = _currentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return false;

                object raw = key.GetValue(
                    ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (!string.Equals(raw as string, writtenCommand, StringComparison.OrdinalIgnoreCase))
                    return false;

                if (!previous.Exists)
                {
                    key.DeleteValue(ValueName, false);
                    return true;
                }

                // A dataless value cannot be recreated through the managed API; leave it be.
                if (previous.RawValue == null) return false;

                key.SetValue(ValueName, previous.RawValue, previous.ValueKind);
                return true;
            }
        }

        internal void WriteCommand(string expectedCommand)
        {
            if (expectedCommand == null) throw new ArgumentNullException("expectedCommand");

            using (var key = _currentUser.CreateSubKey(RunKeyPath))
            {
                key.SetValue(ValueName, expectedCommand, RegistryValueKind.String);
            }
        }

        /// <summary>Deletes the Run value if present. Safe to repeat.</summary>
        internal void RemoveCommand()
        {
            using (var key = _currentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return;
                key.DeleteValue(ValueName, false);
            }
        }

        /// <summary>
        /// Reads the Explorer approval marker. Missing key or value means
        /// <see cref="StartupApproval.Unspecified"/>; registry I/O failures propagate so a
        /// read error is never mistaken for "disabled by the user".
        /// </summary>
        internal StartupApproval ReadApproval()
        {
            using (var key = _currentUser.OpenSubKey(ApprovalKeyPath, false))
            {
                if (key == null) return StartupApproval.Unspecified;
                object raw = key.GetValue(
                    ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                return StartupPolicy.ParseApproval(raw);
            }
        }

        private void ReadRunValue(out bool exists, out string command)
        {
            exists = false;
            command = null;

            using (var key = _currentUser.OpenSubKey(RunKeyPath, false))
            {
                if (key == null) return;

                object missing = new object();
                object raw = key.GetValue(
                    ValueName, missing, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (ReferenceEquals(raw, missing)) return;

                exists = true;
                // Anything but REG_SZ is not a usable command; Reconcile then repairs it.
                command = key.GetValueKind(ValueName) == RegistryValueKind.String
                    ? raw as string
                    : null;
            }
        }
    }
}