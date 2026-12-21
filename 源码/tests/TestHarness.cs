using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using BattleSceneSwitchHost;

internal static class TestHarness
{
    private static int _failed;

    private static void Check(bool condition, string message)
    {
        if (!condition) { _failed++; Console.WriteLine("FAIL: " + message); }
        else Console.WriteLine("ok:   " + message);
    }

    private static bool Rejects(string json, string mustContain)
    {
        try { RuleDoc.FromJson(json); return false; }
        catch (Exception ex) { return ex.Message.IndexOf(mustContain, StringComparison.OrdinalIgnoreCase) >= 0; }
    }

    private static string Normalize(string text)
    {
        return (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd();
    }

    private static void MakePng(string path, int width, int height)
    {
        using (Bitmap bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(200, 30, 60, 90));
            bmp.Save(path, ImageFormat.Png);
        }
    }

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
        string rulesPath = Path.Combine(root, "rules.json");
        string configPath = Path.Combine(root, "config.json");
        try
        {
            string text = File.ReadAllText(rulesPath);
            JVal parsed = JVal.Parse(text);
            JVal rules = parsed.Get("rules");
            Check(rules != null && rules.Kind == JKind.Array && rules.Array.Count == 1, "shipped rules.json has exactly one placeholder rule");
            Check(Normalize(text) == Normalize(RuleDoc.CreateDefaultRulesJson()), "shipped rules.json equals RuleDoc.CreateDefaultRulesJson()");

            JVal rule = rules.Array[0];
            JVal condition = rule.Get("condition");
            Check(rule.Get("id").StringValue == "default_rule" && rule.Get("enabled").BoolValue, "default rule id/enabled are valid");
            int pid = 0;
            Check(rule.Get("personality_id").TryInt(out pid) && pid == 0, "default personality_id is 0 = any ally (no real character id)");
            Check(rule.Get("target_map").StringValue.Contains("请填写"), "default target_map is a Chinese fill-in hint");
            Check(condition.Get("type").StringValue == "skill_use" && condition.Get("mode").StringValue == "skill_only", "default condition is skill_use / skill_only");
            int sid = 0;
            Check(condition.Get("skill_id").TryInt(out sid) && sid == 0, "default skill_id is 0 placeholder");
            Check(condition.Get("skill_name").StringValue.Contains("请填写"), "default skill_name is a Chinese fill-in hint");
            string all = text.ToLowerInvariant();
            Check(!all.Contains("10415") && !all.Contains("1041506") && !all.Contains("cp10") && !all.Contains("warden"), "default has no real character/skill/map values");

            bool placeholderRejected = false;
            try { RuleDoc.FromJson(text); }
            catch (Exception ex) { placeholderRejected = ex.Message.IndexOf("skill_id", StringComparison.OrdinalIgnoreCase) >= 0; }
            Check(placeholderRejected, "unfilled placeholder default is rejected by validation (skill_id)");

            JVal filledRoot = JVal.Parse(text);
            filledRoot.Get("rules").Array[0].Get("condition").Set("skill_id", JVal.Num(1041506));
            filledRoot.Get("rules").Array[0].Set("target_map", JVal.Str("Cp10_C_WardenPhase2"));
            RuleDoc doc = RuleDoc.FromJson(filledRoot.Pretty() + "\r\n");
            Check(doc.Rules.Count == 1 && doc.Rules[0].Enabled && doc.Rules[0].Condition.SkillId == 1041506, "filled-in default becomes a valid skill_use rule");
            Check(doc.Rules[0].Condition.SkillMode == "skill_only", "default skill mode is skill_only");

            string[] types = { "always", "has_active_buff", "round_start_buff_stack_equals", "round_start_without_buff", "round_end_buff_transition", "skill_use" };
            foreach (string type in types) Check(Array.IndexOf(RuleDoc.ConditionTypeNames, type) >= 0, "condition present: " + type);

            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"no_such\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "未知"), "rejects unknown condition");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"skill_use\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "skill_id"), "rejects skill_use without skill_id");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":1041506,\"mode\":\"bogus\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "mode"), "rejects unknown skill mode");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":1041506,\"coin_index\":32},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "coin_index"), "rejects coin_index out of range");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"skill_use\",\"skill_id\":1041506,\"mode\":\"coin_only\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "coin_only"), "rejects coin_only without coin_index");
            RuleDoc coinOnlyDoc = RuleDoc.FromJson("{\"schema_version\":2,\"rules\":[{\"id\":\"coinonly\",\"enabled\":false,\"condition\":{\"type\":\"skill_use\",\"skill_id\":1041501,\"mode\":\"coin_only\",\"coin_index\":2},\"target_map\":\"Cp10_C_WardenPhase2\"}]}");
            Check(coinOnlyDoc.Rules[0].Condition.SkillMode == "coin_only" && coinOnlyDoc.Rules[0].Condition.CoinIndex == 2, "accepts skill_use coin_only with coin_index");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"has_active_buff\",\"keyword\":\"Bad Keyword\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "keyword"), "rejects malformed Buff keyword");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"always\"},\"target_map\":\"BattleMapPreset_Cp10_C_WardenPhase2\"}]}", "target_map"), "rejects map id with prefix");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"same\",\"enabled\":false,\"condition\":{\"type\":\"always\"},\"target_map\":\"Cp10_C_WardenPhase2\"},{\"id\":\"same\",\"enabled\":false,\"condition\":{\"type\":\"always\"},\"target_map\":\"Cp10_C_WardenPhase2\"}]}", "重复"), "rejects duplicate ids");

            RuleDoc customDoc = RuleDoc.FromJson("{\"schema_version\":2,\"rules\":[{\"id\":\"custombg\",\"enabled\":false,\"condition\":{\"type\":\"always\"},\"target_map\":\"!custom_religion\"}]}");
            Check(customDoc.Rules[0].TargetMap == "!custom_religion", "accepts custom background name !custom_religion");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"always\"},\"target_map\":\"!custom_bad name\"}]}", "target_map"), "rejects malformed custom map name");
            Check(Rejects("{\"schema_version\":2,\"rules\":[{\"id\":\"x\",\"condition\":{\"type\":\"always\"},\"target_map\":\"!other_map\"}]}", "target_map"), "rejects ! map name without custom_ prefix");

            string tempRoot = Path.Combine(root, "_custom_map_test_tmp");
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                string src = Path.Combine(tempRoot, "Floor Of Religion");
                Directory.CreateDirectory(src);
                File.WriteAllText(Path.Combine(src, "floor_of_religion.json"),
                    "{\"Name\":\"!custom_religion\",\"Walls\":[{\"Image\":\"Background.png\",\"Position\":[0,0,10],\"Rotation\":[0,0,0],\"Scale\":[6,6,1]}],\"Floors\":[{\"Image\":\"Floor.png\",\"Position\":[0,0,0],\"Rotation\":[90,0,0],\"Scale\":[8,14,1]}]}", new UTF8Encoding(false));
                MakePng(Path.Combine(src, "Background.png"), 8, 8);
                MakePng(Path.Combine(src, "Floor.png"), 8, 8);
                File.WriteAllText(Path.Combine(src, "ignored.dll"), "not copied", new UTF8Encoding(false));

                CustomMapInfo customInfo = CustomMapPackage.Inspect(src);
                Check(customInfo.Name == "!custom_religion" && customInfo.ImagePaths.Count == 2, "inspects custom map JSON and referenced images");
                string dataRoot = Path.Combine(tempRoot, "plugin");
                Directory.CreateDirectory(dataRoot);
                CustomMapPackage.Import(customInfo, dataRoot);
                string imported = CustomMapPackage.DestinationFolder(customInfo, dataRoot);
                Check(File.Exists(Path.Combine(imported, "floor_of_religion.json")) &&
                    File.Exists(Path.Combine(imported, "Background.png")) &&
                    File.Exists(Path.Combine(imported, "Floor.png")), "imports JSON and referenced images into plugin data");
                Check(File.Exists(Path.Combine(imported, "layout.tsv")) &&
                    File.Exists(Path.Combine(imported, "layer_0.raw")) &&
                    File.Exists(Path.Combine(imported, "layer_1.raw")),
                    "import writes native raw-image layout and RGBA files");
                string layout = File.Exists(Path.Combine(imported, "layout.tsv")) ? File.ReadAllText(Path.Combine(imported, "layout.tsv")) : "";
                Check(layout.Contains("name=!custom_religion") && layout.Contains("layer\tWalls\tlayer_0.raw") &&
                    layout.Contains("layer\tFloors\tlayer_1.raw"), "native layout keeps layer order and transforms");
                Check(!File.Exists(Path.Combine(imported, "ignored.dll")), "import ignores unreferenced non-image files");

                string badSrc = Path.Combine(tempRoot, "badmap");
                Directory.CreateDirectory(badSrc);
                File.WriteAllText(Path.Combine(badSrc, "m.json"),
                    "{\"Name\":\"!custom_x\",\"Walls\":[{\"Image\":\"../escape.png\"}]}", new UTF8Encoding(false));
                bool pathRejected = false;
                try { CustomMapPackage.Inspect(badSrc); }
                catch (Exception ex) { pathRejected = ex.Message.IndexOf("不能走出地图文件夹") >= 0; }
                Check(pathRejected, "rejects custom map image path traversal");

                string sample = Path.Combine(root, "导入背景", "Floor Of Religion");
                if (Directory.Exists(sample))
                {
                    CustomMapInfo actual = CustomMapPackage.Inspect(sample);
                    Check(actual.Name == "!custom_religion" && actual.ImagePaths.Count == 3 && actual.Layers.Count == 3,
                        "provided Floor Of Religion sample validates (3 layers / 3 images)");
                    string actualRoot = Path.Combine(tempRoot, "plugin_actual");
                    Directory.CreateDirectory(actualRoot);
                    CustomMapPackage.Import(actual, actualRoot);
                    string actualImported = CustomMapPackage.DestinationFolder(actual, actualRoot);
                    string actualLayout = File.Exists(Path.Combine(actualImported, "layout.tsv")) ?
                        File.ReadAllText(Path.Combine(actualImported, "layout.tsv")) : "";
                    Check(actualLayout.Split(new[] { "layer\t" }, StringSplitOptions.None).Length == 4 &&
                        File.Exists(Path.Combine(actualImported, "layer_2.raw")),
                        "provided Floor Of Religion sample converts to three native layers");
                }
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }

            AppConfig config = SettingsStore.LoadOrCreate(configPath);
            Check(config.Enable && config.AutoInject, "default config enables auto-inject");
            Check(config.MinimizeToTray, "default config enables close-to-tray background mode");
            Check(config.NativePollMs >= 0 && config.ReleaseHoldMs >= 0, "config numbers are sane");
            Check(config.FadeOutMs == 150 && config.FadeInMs == 450, "default fade durations are 150 ms out / 450 ms in");
            string zeroCfg = Path.Combine(Path.GetTempPath(), "bss_zero_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(zeroCfg, "{\"native_poll_ms\":0,\"fade_out_ms\":250,\"fade_in_ms\":1999}", new UTF8Encoding(false));
                AppConfig zc = SettingsStore.LoadOrCreate(zeroCfg);
                Check(zc.NativePollMs == 0, "native_poll_ms accepts zero (evaluate every game frame)");
                Check(zc.FadeOutMs == 150 && zc.FadeInMs == 2000, "fade durations normalize to FADE_TIME choices");
                Check(AppConfig.NormalizeFadeMs(0) == 0 && AppConfig.NormalizeFadeMs(50) == 50 && AppConfig.NormalizeFadeMs(450) == 450,
                    "FADE_TIME choices preserve allowed values");
            }
            finally { try { File.Delete(zeroCfg); } catch { } }

            string runtimePath = Path.Combine(root, "runtime_rules.tsv");
            int written = SettingsStore.WriteRuntime(runtimePath, doc, config);
            Check(written == 1, "runtime writer emits one enabled rule");
            string runtime = File.ReadAllText(runtimePath);
            Check(runtime.Contains("version=2\n") && runtime.Contains("enabled=1\n") && runtime.Contains("rule\tdefault_rule\t100\t0\tskill_use\t\t\t0\t1041506\tCp10_C_WardenPhase2\t0\t1\tskill_only\t-1"),
                "runtime TSV matches native contract (placeholder filled fixture)");
            Check(runtime.Contains("fade_out_ms=150\nfade_in_ms=450\n"), "runtime TSV carries fade durations");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine("EXCEPTION: " + ex);
        }
        Console.WriteLine(_failed == 0 ? "ALL TESTS PASSED" : "FAILED: " + _failed.ToString());
        return _failed == 0 ? 0 : 1;
    }
}
