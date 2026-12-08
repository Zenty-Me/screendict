using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace ScreenDict.Core
{
    public sealed class SettingsFile
    {
        private const int SchemaVersion = 1;

        private readonly object _gate = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        public SettingsFile()
            : this(DefaultPath())
        {
        }

        public SettingsFile(string filePath)
        {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath is required.", "filePath");
            FilePath = Path.GetFullPath(filePath);
        }

        public string FilePath { get; private set; }

        private static string DefaultPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "screendict",
                "settings.json");
        }

        public AppSettings Load()
        {
            lock (_gate)
            {
                if (!File.Exists(FilePath)) return new AppSettings();

                var text = File.ReadAllText(FilePath);
                Dictionary<string, object> root;
                try
                {
                    root = _json.DeserializeObject(text) as Dictionary<string, object>;
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException("settings.json is not valid JSON.", ex);
                }

                if (root == null) throw new InvalidDataException("settings.json root must be an object.");
                if (JsonValues.GetInt(root, "version", -1) != SchemaVersion)
                    throw new InvalidDataException("Unsupported settings.json version.");

                var settings = new AppSettings
                {
                    HotkeyModifiers = JsonValues.GetInt(root, "hotkeyModifiers", 1),
                    HotkeyVk = JsonValues.GetInt(root, "hotkeyVk", 90),
                    QuickHotkeyModifiers = JsonValues.GetInt(root, "quickHotkeyModifiers", 1),
                    QuickHotkeyVk = JsonValues.GetInt(root, "quickHotkeyVk", 81),
                    // Missing or null falls back to true; an explicit false is kept.
                    ReviewAutoAudio = JsonValues.GetBool(root, "reviewAutoAudio", true),
                    DailyNewLimit = JsonValues.GetInt(root, "dailyNewLimit", 100),
                    DailyReviewLimit = JsonValues.GetInt(root, "dailyReviewLimit", 100),
                    UsAudio = JsonValues.GetBool(root, "usAudio", true),
                    OutfoxSearchUserId = JsonValues.GetString(root, "outfoxSearchUserId"),
                    // Missing or null means the user never turned the cache off.
                    AllowStaleCache = JsonValues.GetBool(root, "allowStaleCache", true),
                    // Missing or null means the startup entry was never requested.
                    RunAtStartup = JsonValues.GetBool(root, "runAtStartup", false),
                    QuickLauncherX = JsonValues.GetNullableInt(root, "quickLauncherX"),
                    QuickLauncherY = JsonValues.GetNullableInt(root, "quickLauncherY"),
                    TranslationProvider = NormalizeProvider(JsonValues.GetString(root, "translationProvider")),
                    OpenAiBaseUrl = JsonValues.GetString(root, "openAiBaseUrl"),
                    OpenAiApiKey = JsonValues.GetString(root, "openAiApiKey"),
                    OpenAiModel = JsonValues.GetString(root, "openAiModel"),
                    OpenAiTimeoutMs = JsonValues.GetInt(root, "openAiTimeoutMs", 15000)
                };

                if (!settings.QuickLauncherX.HasValue || !settings.QuickLauncherY.HasValue)
                {
                    settings.QuickLauncherX = null;
                    settings.QuickLauncherY = null;
                }

                if (settings.DailyNewLimit < 0)
                    throw new InvalidDataException("settings.json has a negative dailyNewLimit.");
                if (settings.DailyReviewLimit < 0)
                    throw new InvalidDataException("settings.json has a negative dailyReviewLimit.");
                if (settings.OpenAiTimeoutMs < 0)
                    throw new InvalidDataException("settings.json has a negative openAiTimeoutMs.");

                return settings;
            }
        }

        public void Save(AppSettings settings)
        {
            if (settings == null) throw new ArgumentNullException("settings");

            var root = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "version", SchemaVersion },
                { "hotkeyModifiers", settings.HotkeyModifiers },
                { "hotkeyVk", settings.HotkeyVk },
                { "quickHotkeyModifiers", settings.QuickHotkeyModifiers },
                { "quickHotkeyVk", settings.QuickHotkeyVk },
                { "reviewAutoAudio", settings.ReviewAutoAudio },
                { "dailyNewLimit", settings.DailyNewLimit },
                { "dailyReviewLimit", settings.DailyReviewLimit },
                { "usAudio", settings.UsAudio },
                { "allowStaleCache", settings.AllowStaleCache },
                { "outfoxSearchUserId", settings.OutfoxSearchUserId ?? "" },
                { "runAtStartup", settings.RunAtStartup },
                { "translationProvider", NormalizeProvider(settings.TranslationProvider) },
                { "openAiBaseUrl", settings.OpenAiBaseUrl ?? "" },
                { "openAiApiKey", settings.OpenAiApiKey ?? "" },
                { "openAiModel", settings.OpenAiModel ?? "" },
                { "openAiTimeoutMs", settings.OpenAiTimeoutMs > 0 ? settings.OpenAiTimeoutMs : 15000 }
            };

            if (settings.QuickLauncherX.HasValue && settings.QuickLauncherY.HasValue)
            {
                root["quickLauncherX"] = settings.QuickLauncherX.Value;
                root["quickLauncherY"] = settings.QuickLauncherY.Value;
            }

            lock (_gate)
            {
                AtomicTextFile.Write(FilePath, _json.Serialize(root));
            }
        }

        public static string NormalizeProvider(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "google";
            string s = value.Trim().ToLowerInvariant();
            if (s == "youdao" || s == "openai" || s == "google") return s;
            return "google";
        }
    }
}