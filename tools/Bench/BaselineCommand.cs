using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using Microsoft.Win32;
using ScreenDict.Core;
using ScreenDict.Ocr;

namespace ScreenDict.Bench
{
    /// <summary>baseline: OCR accuracy (CER) and latency over a corpus manifest.</summary>
    public static class BaselineCommand
    {
        private sealed class Group
        {
            public int Samples;
            public int Empty;
            public long EditSum;
            public long TruthChars;
            public readonly List<double> Times = new List<double>();

            public void Add(string ocrText, string truthText, double ms)
            {
                Samples++;
                if (ocrText.Length == 0) Empty++;
                EditSum += Stats.Levenshtein(ocrText, truthText);
                TruthChars += truthText.Length;
                Times.Add(ms);
            }

            public double Cer { get { return TruthChars == 0 ? 0 : (double)EditSum / TruthChars; } }
        }

        public static int Run(string[] argv)
        {
            var args = Args.Parse(argv, 1, new[] { "corpus", "languages", "scales", "out" }, new string[0]);
            if (args.Error.Length > 0) return Program.Fail("baseline", args.Error);

            var corpusPath = args.Get("corpus", "");
            if (corpusPath.Length == 0) return Program.Fail("baseline", "--corpus <manifest.json> is required");
            if (!File.Exists(corpusPath)) return Program.Fail("baseline", "corpus not found: " + corpusPath);

            var languages = args.GetList("languages", new[] { "en-US", "zh-Hans-CN" });
            var scales = new List<double>();
            foreach (var item in args.GetIntList("scales", new[] { 1, 2 }))
            {
                double value;
                if (!double.TryParse(item.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || value <= 0)
                    return Program.Fail("baseline", "bad --scales value: " + item);
                scales.Add(value);
            }

            var outDir = Program.OutDir(args);
            var result = new BenchResult("baseline");
            var corpus = Corpus.Load(corpusPath);

            var environment = MachineInfo.Collect();
            environment["corpus"] = corpus.Path;
            environment["corpusSpotChecked"] = corpus.SpotChecked;
            environment["corpusSynthetic"] = corpus.Synthetic;
            environment["corpusItems"] = corpus.Items.Count;
            result.AddData(environment);

            var rows = new List<object>();
            var table = new List<string[]>
            {
                new[] { "language", "scale", "status", "samples", "empty", "editDist", "truthChars", "CER", "ocrP50ms", "ocrP95ms", "ocrMaxms" }
            };
            var sceneTable = new List<string[]>
            {
                new[] { "language", "scale", "scene", "samples", "empty", "editDist", "truthChars", "CER", "p50ms", "p95ms", "maxms" }
            };

            var installed = MachineInfo.ProbeOcrLanguages();
            result.AddData(new Dictionary<string, object>
            {
                { "installedOcrLanguages", installed },
                { "requestedLanguages", languages },
                { "scales", scales }
            });

            if (corpus.Items.Count == 0)
            {
                result.Fail("baseline/corpus", "corpus has no items: " + corpus.Path);
            }

            foreach (var language in languages)
            {
                foreach (var scale in scales)
                {
                    var id = "baseline/" + language + "@" + scale.ToString("0.##", CultureInfo.InvariantCulture);
                    WindowsOcrService service;
                    try
                    {
                        service = new WindowsOcrService(language, scale, true);
                    }
                    catch (Exception ex)
                    {
                        result.Skip(id, "ocr engine unavailable: " + ex.GetType().Name + " " + ex.Message);
                        rows.Add(Row(language, scale, "SKIP", 0, 0, 0, 0, 0, new double[0], null));
                        continue;
                    }

                    if (string.IsNullOrEmpty(service.CurrentLanguage))
                    {
                        result.Skip(id, "language pack not installed; installed: " +
                                        (installed.Length == 0 ? "(none)" : string.Join(",", installed)));
                        rows.Add(Row(language, scale, "SKIP", 0, 0, 0, 0, 0, new double[0], null));
                        continue;
                    }

                    var overall = new Group();
                    var scenes = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
                    var missing = 0;
                    var samples = 0;

                    foreach (var sample in corpus.Items)
                    {
                        if (sample.Image.Length == 0 || !File.Exists(sample.Image))
                        {
                            missing++;
                            continue;
                        }

                        Bitmap source;
                        try
                        {
                            source = Images.Load(sample.Image);
                        }
                        catch (Exception)
                        {
                            missing++;
                            continue;
                        }

                        using (source)
                        using (var cropped = Images.CropClamped(source, sample.Rect))
                        {
                            var watch = Stopwatch.StartNew();
                            LookupResult<string> ocr;
                            try
                            {
                                ocr = FixtureSuite.Sync(service.RecognizeAsync(cropped, CancellationToken.None));
                            }
                            catch (Exception ex)
                            {
                                result.Fail(id, "recognize threw " + ex.GetType().Name + ": " + ex.Message);
                                break;
                            }
                            watch.Stop();

                            var ocrText = ocr.Error == ErrorCode.None && ocr.Value != null
                                ? TextRules.CleanOcrText(ocr.Value)
                                : "";
                            var truthText = TextRules.CleanOcrText(sample.Truth ?? "");
                            var ms = watch.Elapsed.TotalMilliseconds;

                            overall.Add(ocrText, truthText, ms);
                            Group sceneGroup;
                            if (!scenes.TryGetValue(sample.Scene, out sceneGroup))
                            {
                                sceneGroup = new Group();
                                scenes[sample.Scene] = sceneGroup;
                            }
                            sceneGroup.Add(ocrText, truthText, ms);
                            samples++;
                        }
                    }

                    if (samples == 0)
                    {
                        result.Fail(id, "no readable images (missing=" + missing + ")");
                        rows.Add(Row(language, scale, "FAIL", 0, 0, 0, 0, 0, new double[0], null));
                        continue;
                    }

                    var percentiles = Stats.Percentiles(overall.Times);
                    var detail = string.Format(CultureInfo.InvariantCulture,
                        "{0} samples, empty {1}, CER {2:0.000}, p95 {3:0}ms{4}",
                        overall.Samples, overall.Empty, overall.Cer, (double)percentiles["p95"],
                        missing > 0 ? ", missing images " + missing : "");
                    result.Pass(id, detail, (double)percentiles["p50"]);

                    var row = Row(language, scale, "PASS", overall.Samples, overall.Empty,
                        overall.EditSum, overall.TruthChars, overall.Cer, overall.Times.ToArray(), percentiles);
                    row["scene"] = SceneRows(language, scale, scenes);
                    rows.Add(row);
                    table.Add(new[]
                    {
                        language, scale.ToString("0.##", CultureInfo.InvariantCulture), "PASS",
                        overall.Samples.ToString(CultureInfo.InvariantCulture),
                        overall.Empty.ToString(CultureInfo.InvariantCulture),
                        overall.EditSum.ToString(CultureInfo.InvariantCulture),
                        overall.TruthChars.ToString(CultureInfo.InvariantCulture),
                        overall.Cer.ToString("0.000", CultureInfo.InvariantCulture),
                        Fmt((double)percentiles["p50"]), Fmt((double)percentiles["p95"]), Fmt((double)percentiles["max"])
                    });

                    foreach (var pair in scenes)
                    {
                        var scenePercentiles = Stats.Percentiles(pair.Value.Times);
                        sceneTable.Add(new[]
                        {
                            language, scale.ToString("0.##", CultureInfo.InvariantCulture), pair.Key,
                            pair.Value.Samples.ToString(CultureInfo.InvariantCulture),
                            pair.Value.Empty.ToString(CultureInfo.InvariantCulture),
                            pair.Value.EditSum.ToString(CultureInfo.InvariantCulture),
                            pair.Value.TruthChars.ToString(CultureInfo.InvariantCulture),
                            pair.Value.Cer.ToString("0.000", CultureInfo.InvariantCulture),
                            Fmt((double)scenePercentiles["p50"]), Fmt((double)scenePercentiles["p95"]),
                            Fmt((double)scenePercentiles["max"])
                        });
                    }
                }
            }

            result.AddData(new Dictionary<string, object> { { "results", rows } });
            if (table.Count > 0) result.AddTable(table.ToArray());
            if (sceneTable.Count > 1) result.AddTable(sceneTable.ToArray());

            var tools = ComparableTools.Find();
            result.AddData(new Dictionary<string, object> { { "comparableTools", tools } });
            if (tools.Count == 0)
                result.Skip("baseline/comparableTools", "none installed (Pot/ScreenTranslator/Saladict)");
            else
                result.Pass("baseline/comparableTools", string.Join("; ", tools));

            return Program.Finish(result, outDir, "baseline");
        }

        private static List<object> SceneRows(string language, double scale, Dictionary<string, Group> scenes)
        {
            var list = new List<object>();
            foreach (var pair in scenes)
            {
                var percentiles = Stats.Percentiles(pair.Value.Times);
                list.Add(new Dictionary<string, object>
                {
                    { "scene", pair.Key },
                    { "samples", pair.Value.Samples },
                    { "emptyCount", pair.Value.Empty },
                    { "editDistanceSum", pair.Value.EditSum },
                    { "truthCharsSum", pair.Value.TruthChars },
                    { "cer", Math.Round(pair.Value.Cer, 5) },
                    { "ocrP50Ms", Math.Round((double)percentiles["p50"], 3) },
                    { "ocrP95Ms", Math.Round((double)percentiles["p95"], 3) },
                    { "ocrMaxMs", Math.Round((double)percentiles["max"], 3) }
                });
            }
            return list;
        }

        private static Dictionary<string, object> Row(string language, double scale, string status,
            int samples, int empty, long editSum, long truthChars, double cer, double[] times,
            Dictionary<string, object> percentiles)
        {
            var row = new Dictionary<string, object>
            {
                { "language", language },
                { "scale", scale },
                { "status", status },
                { "samples", samples },
                { "emptyCount", empty },
                { "editDistanceSum", editSum },
                { "truthCharsSum", truthChars },
                { "cer", Math.Round(cer, 5) }
            };
            if (percentiles != null)
            {
                row["ocrP50Ms"] = Math.Round((double)percentiles["p50"], 3);
                row["ocrP95Ms"] = Math.Round((double)percentiles["p95"], 3);
                row["ocrMaxMs"] = Math.Round((double)percentiles["max"], 3);
            }
            return row;
        }

        private static string Fmt(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Looks for desktop translation tools a ScreenDict baseline could be compared against.</summary>
    public static class ComparableTools
    {
        public static List<string> Find()
        {
            var found = new List<string>();
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            var candidates = new List<string>
            {
                Path.Combine(local, @"Programs\pot\pot.exe"),
                Path.Combine(programFiles, @"pot\pot.exe"),
                Path.Combine(programFilesX86, @"pot\pot.exe"),
                Path.Combine(local, @"Programs\Screen Translator\ScreenTranslator.exe"),
                Path.Combine(programFiles, @"Screen Translator\ScreenTranslator.exe"),
                Path.Combine(programFilesX86, @"Screen Translator\ScreenTranslator.exe"),
                Path.Combine(local, @"Programs\Saladict\Saladict.exe"),
                Path.Combine(programFiles, @"Saladict\Saladict.exe")
            };
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate) && !found.Contains(candidate)) found.Add(candidate);
            }

            foreach (var name in new[] { "pot", "pot-app", "Screen Translator", "Saladict" })
            {
                if (found.Count > 0) break;
                var display = FindInUninstallRegistry(name);
                if (display != null && !found.Contains(display)) found.Add(display);
            }
            return found;
        }

        private static string FindInUninstallRegistry(string name)
        {
            var roots = new[]
            {
                Registry.CurrentUser, Registry.LocalMachine
            };
            var subKeys = new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            };
            foreach (var root in roots)
            {
                foreach (var subKey in subKeys)
                {
                    try
                    {
                        using (var key = root.OpenSubKey(subKey))
                        {
                            if (key == null) continue;
                            foreach (var childName in key.GetSubKeyNames())
                            {
                                using (var child = key.OpenSubKey(childName))
                                {
                                    if (child == null) continue;
                                    var displayName = Convert.ToString(child.GetValue("DisplayName"), CultureInfo.InvariantCulture) ?? "";
                                    if (displayName.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    var location = Convert.ToString(child.GetValue("DisplayIcon"), CultureInfo.InvariantCulture) ?? "";
                                    return location.Length > 0 ? displayName + " (" + location + ")" : displayName;
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return null;
        }
    }
}