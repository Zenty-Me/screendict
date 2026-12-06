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
        /// True when Windows currently has an enabled startup entry, whatever its command text;
        /// null when the approval marker cannot be read, so the caller does not guess. Used to
        /// read back the registry after a write that may have failed.
        /// </summary>
        internal bool? IsEnabledInRegistry(string expectedCommand)
        {
            var action = Check(true, expectedCommand);
            if (action == StartupAction.ReportUnknown) return null;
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
                return ReadRunSnapshot(key);
            }
        }

        /// <summary>
        /// Restores <paramref name="previous"/> only while the Run value is still the REG_SZ
        /// <paramref name="writtenCommand"/> we wrote; a concurrent user edit wins and is left
        /// alone. Returns true when the snapshot was restored.
        /// </summary>
        internal bool RestoreRunSnapshot(StartupRunSnapshot previous, string writtenCommand)
        {
            if (previous == null || string.IsNullOrEmpty(writtenCommand)) return false;

            using (var key = _currentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return false;

                object raw = key.GetValue(
                    ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                // A missing or non-REG_SZ value is not the one we wrote, so it is not ours to undo.
                if (raw == null) return false;
                if (key.GetValueKind(ValueName) != RegistryValueKind.String) return false;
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

        /// <summary>
        /// Restores <paramref name="previous"/> only while the Run value is still missing, the
        /// state <see cref="RemoveCommand"/> leaves behind; a concurrent user write wins and is
        /// left alone. Returns true when the entry is back to its pre-remove state.
        /// </summary>
        internal bool RestoreRunSnapshotAfterRemove(StartupRunSnapshot previous)
        {
            if (previous == null) return false;

            using (var key = _currentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return !previous.Exists;

                object missing = new object();
                object raw = key.GetValue(
                    ValueName, missing, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (!ReferenceEquals(raw, missing)) return false;
                if (!previous.Exists) return true;

                // A dataless value cannot be recreated through the managed API; leave it be.
                if (previous.RawValue == null) return false;

                key.SetValue(ValueName, previous.RawValue, previous.ValueKind);
                return true;
            }
        }

        /// <summary>
        /// Repairs the command of an existing, approved entry without ever creating one. The value
        /// is rewritten only while it still holds what was inspected and Windows still approves it;
        /// a delete or a StartupApproved change in between wins. The freshly reconciled action is
        /// returned either way, so the caller can follow an external delete or disable.
        /// </summary>
        internal StartupAction TryRepairExistingCommand(bool requested, string expectedCommand)
        {
            StartupRunSnapshot observed = TryReadRunSnapshot();
            StartupAction action = StartupPolicy.Reconcile(
                requested, observed.Exists, CommandOf(observed), expectedCommand, ReadApproval());
            if (action != StartupAction.RepairCommand) return action;

            // Re-read and rewrite through one writable handle: the entry must not reappear after
            // the user removed it, nor be rewritten after its approval state or value moved.
            // The key is opened, never created, so a deleted Run key stays deleted.
            using (var key = _currentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null)
                    return StartupPolicy.Reconcile(requested, false, null, expectedCommand, ReadApproval());

                StartupRunSnapshot current = ReadRunSnapshot(key);
                StartupAction fresh = StartupPolicy.Reconcile(
                    requested, current.Exists, CommandOf(current), expectedCommand, ReadApproval());
                if (fresh != StartupAction.RepairCommand ||
                    current.ValueKind != observed.ValueKind ||
                    !RawValuesEqual(current.RawValue, observed.RawValue))
                    return fresh;

                key.SetValue(ValueName, expectedCommand, RegistryValueKind.String);
                return StartupAction.Keep;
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

                object missing = new object();
                object raw = key.GetValue(
                    ValueName, missing, RegistryValueOptions.DoNotExpandEnvironmentNames);
                if (ReferenceEquals(raw, missing)) return StartupApproval.Unspecified;
                // Anything but REG_BINARY is not a marker this code can interpret.
                if (key.GetValueKind(ValueName) != RegistryValueKind.Binary)
                    return StartupApproval.Unknown;
                return StartupPolicy.ParseApproval(raw);
            }
        }

        // Reads the Run value through an already-open key; a caller holding it writable must not
        // lose the handle between the check and the write.
        private static StartupRunSnapshot ReadRunSnapshot(RegistryKey key)
        {
            if (key == null) return new StartupRunSnapshot(false, RegistryValueKind.Unknown, null);

            object missing = new object();
            object raw = key.GetValue(
                ValueName, missing, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (ReferenceEquals(raw, missing))
                return new StartupRunSnapshot(false, RegistryValueKind.Unknown, null);

            return new StartupRunSnapshot(true, key.GetValueKind(ValueName), raw);
        }

        // Value comparison for raw registry data: arrays compare by content, scalars by value.
        // Reference equality would report every REG_BINARY / REG_MULTI_SZ read as a change.
        private static bool RawValuesEqual(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;

            var bytesA = a as byte[];
            var bytesB = b as byte[];
            if (bytesA != null || bytesB != null)
            {
                if (bytesA == null || bytesB == null || bytesA.Length != bytesB.Length) return false;
                for (var i = 0; i < bytesA.Length; i++)
                {
                    if (bytesA[i] != bytesB[i]) return false;
                }
                return true;
            }

            var stringsA = a as string[];
            var stringsB = b as string[];
            if (stringsA != null || stringsB != null)
            {
                if (stringsA == null || stringsB == null || stringsA.Length != stringsB.Length) return false;
                for (var i = 0; i < stringsA.Length; i++)
                {
                    if (!string.Equals(stringsA[i], stringsB[i], StringComparison.Ordinal)) return false;
                }
                return true;
            }

            return object.Equals(a, b);
        }

        private void ReadRunValue(out bool exists, out string command)
        {
            StartupRunSnapshot snapshot = TryReadRunSnapshot();
            exists = snapshot.Exists;
            command = CommandOf(snapshot);
        }

        // Anything but REG_SZ is not a usable command; Reconcile then repairs it.
        private static string CommandOf(StartupRunSnapshot snapshot)
        {
            if (snapshot == null || !snapshot.Exists) return null;
            return snapshot.ValueKind == RegistryValueKind.String ? snapshot.RawValue as string : null;
        }
    }
}