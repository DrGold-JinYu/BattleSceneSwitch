using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BattleSceneSwitchHost
{
    internal sealed class AppConfig
    {
        public bool Enable = true;
        public bool AutoInject = true;
        public bool ReloadOnChange = true;
        public bool LogSkills = false;
        public bool MinimizeToTray = true;
        public int PollMs = 1000;
        public int NativePollMs = 120;
        public int ReleaseHoldMs = 2000;
        public int FadeOutMs = 150;
        public int FadeInMs = 450;

        public static readonly int[] FadeTimeChoices = { 0, 50, 150, 450, 1000, 2000 };

        public static int NormalizeFadeMs(int milliseconds)
        {
            int best = FadeTimeChoices[0];
            for (int i = 1; i < FadeTimeChoices.Length; i++)
            {
                if (Math.Abs(milliseconds - FadeTimeChoices[i]) < Math.Abs(milliseconds - best))
                    best = FadeTimeChoices[i];
            }
            return best;
        }
    }

    internal sealed class RuleCondition
    {
        public string Type;
        public string Keyword = "";
        public string FromKeyword = "";
        public string DisplayName = "";
        public string SkillName = "";
        public string SkillMode = "skill_only";
        public int Stack;
        public long SkillId;
        public int CoinIndex = -1;
    }

    internal sealed class SwitchRule
    {
        public string Id;
        public bool Enabled = true;
        public int Priority;
        public int PersonalityId;
        public string PersonalityName = "";
        public RuleCondition Condition;
        public string TargetMap = "";
        public double MapSize;
        public bool PreserveCamera = true;
    }

    internal sealed class RuleDoc
    {
        public int SchemaVersion = 2;
        public List<SwitchRule> Rules = new List<SwitchRule>();

        private static readonly Regex Identifier = new Regex("^[A-Za-z0-9_.:-]{1,47}$", RegexOptions.CultureInvariant);
        private static readonly Regex Keyword = new Regex("^[A-Za-z_][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
        private static readonly Regex MapId = new Regex("^[A-Za-z0-9_.-]{1,95}$", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> ConditionTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "always",
            "has_active_buff",
            "round_start_buff_stack_equals",
            "round_start_without_buff",
            "round_end_buff_transition",
            "skill_use"
        };

        public static readonly string[] ConditionTypeNames =
        {
            "always",
            "has_active_buff",
            "round_start_buff_stack_equals",
            "round_start_without_buff",
            "round_end_buff_transition",
            "skill_use"
        };

        public static string ConditionLabel(string type)
        {
            switch (type)
            {
                case "always": return "always — 进入战斗后始终成立";
                case "has_active_buff": return "has_active_buff — 拥有激活 Buff";
                case "round_start_buff_stack_equals": return "round_start_buff_stack_equals — 回合开始时 Buff 层数等于";
                case "round_start_without_buff": return "round_start_without_buff — 回合开始时没有该 Buff";
                case "round_end_buff_transition": return "round_end_buff_transition — 回合内 from → to 转化";
                case "skill_use": return "skill_use — 指定我方角色使用指定技能";
                default: return type;
            }
        }

        /// <summary>
        /// The built-in placeholder document: exactly one rule, no real character,
        /// skill, buff or map values.  It intentionally fails validation until the
        /// user replaces the Chinese "请填写" hints.
        /// </summary>
        public static string CreateDefaultRulesJson()
        {
            JVal root = JVal.Obj();
            root.Set("schema_version", JVal.Num(2));
            JVal rules = JVal.Arr();
            JVal rule = JVal.Obj();
            rule.Set("id", JVal.Str("default_rule"));
            rule.Set("enabled", JVal.Bool(true));
            rule.Set("priority", JVal.Num(100));
            rule.Set("personality_id", JVal.Num(0));
            rule.Set("personality_name", JVal.Str("请填写：把 personality_id 改为我方角色 origin ID；0=任意友方"));
            JVal cond = JVal.Obj();
            cond.Set("type", JVal.Str("skill_use"));
            cond.Set("skill_id", JVal.Num(0));
            cond.Set("mode", JVal.Str("skill_only"));
            cond.Set("skill_name", JVal.Str("请填写：把 skill_id 改为技能 ID 数字（见 native.log 中的 skillID）"));
            rule.Set("condition", cond);
            rule.Set("target_map", JVal.Str("请填写：目标地图 preset 名或 !custom_ 背景名（不要带 BattleMapPreset_ 前缀）"));
            rule.Set("map_size", JVal.Num(0));
            rule.Set("preserve_camera", JVal.Bool(true));
            rules.Add(rule);
            root.Set("rules", rules);
            return root.Pretty() + "\r\n";
        }

        public static RuleDoc FromJson(string text)
        {
            return FromRoot(JVal.Parse(text));
        }

        public static RuleDoc FromRoot(JVal root)
        {
            RuleDoc doc = new RuleDoc();
            if (root == null || root.Kind != JKind.Object) throw new FormatException("rules.json 顶层必须是对象");
            JVal ver = root.Get("schema_version");
            int schema;
            if (ver == null || !ver.TryInt(out schema) || schema != 2)
                throw new FormatException("rules.json 的 schema_version 必须为 2");
            JVal arr = root.Get("rules");
            if (arr == null || arr.Kind != JKind.Array) throw new FormatException("rules.json 缺少 rules 数组");
            if (arr.Array.Count > 64) throw new FormatException("rules 数组最多 64 条");
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            HashSet<int> priorities = new HashSet<int>();
            int enabledCount = 0;
            for (int i = 0; i < arr.Array.Count; i++)
            {
                JVal r = arr.Array[i];
                string where = "rules[" + i + "]";
                if (r == null || r.Kind != JKind.Object) throw new FormatException(where + " 必须是对象");
                SwitchRule rule = ParseRule(r, where, doc);
                if (!ids.Add(rule.Id)) throw new FormatException(where + ".id 重复: " + rule.Id);
                if (rule.Enabled) enabledCount++;
                doc.Rules.Add(rule);
            }
            if (enabledCount > 32) throw new FormatException("启用的规则最多 32 条（原生引擎上限）");
            return doc;
        }

        private static string RequiredString(JVal obj, string key, string where)
        {
            JVal v = obj.Get(key);
            if (v == null || v.Kind != JKind.String) throw new FormatException(where + "." + key + " 必须是字符串");
            return v.StringValue;
        }

        private static bool IsValidMapTarget(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 95) return false;
            if (value.StartsWith("BattleMapPreset_", StringComparison.Ordinal)) return false;
            if (value.StartsWith(CustomMapPackage.NamePrefix, StringComparison.Ordinal))
                return CustomMapPackage.IsValidName(value);
            return MapId.IsMatch(value);
        }

        private static void OptionalString(JVal obj, string key, out string value, string where)
        {
            value = "";
            JVal v = obj.Get(key);
            if (v == null) return;
            if (v.Kind != JKind.String) throw new FormatException(where + "." + key + " 必须是字符串");
            value = v.StringValue;
        }

        private static SwitchRule ParseRule(JVal r, string where, RuleDoc doc)
        {
            SwitchRule rule = new SwitchRule();
            rule.Id = RequiredString(r, "id", where);
            if (!Identifier.IsMatch(rule.Id)) throw new FormatException(where + ".id 只能包含 1–47 个 ASCII 字母/数字/_.:-");
            JVal en = r.Get("enabled");
            if (en != null)
            {
                if (en.Kind != JKind.Bool) throw new FormatException(where + ".enabled 必须是 true/false");
                rule.Enabled = en.BoolValue;
            }
            int priority = 0;
            JVal pv = r.Get("priority");
            if (pv != null)
            {
                if (!pv.TryInt(out priority) || priority < 0 || priority > 1000000)
                    throw new FormatException(where + ".priority 必须是 0–1000000 的整数");
            }
            rule.Priority = priority;
            int pid = 0;
            JVal pj = r.Get("personality_id");
            if (pj != null)
            {
                if (!pj.TryInt(out pid) || pid < 0 || pid > 99999999)
                    throw new FormatException(where + ".personality_id 必须是 0–99999999 的整数（0 = 任意友方）");
            }
            rule.PersonalityId = pid;
            OptionalString(r, "personality_name", out rule.PersonalityName, where);

            JVal c = r.Get("condition");
            if (c == null || c.Kind != JKind.Object) throw new FormatException(where + ".condition 必须是对象");
            string type = RequiredString(c, "type", where + ".condition");
            if (!ConditionTypes.Contains(type))
                throw new FormatException(where + ".condition.type 未知: " + type + "；可选: " + string.Join(", ", ConditionTypeNames));
            rule.Condition = new RuleCondition { Type = type };
            OptionalString(c, "display_name", out rule.Condition.DisplayName, where + ".condition");
            switch (type)
            {
                case "has_active_buff":
                case "round_start_without_buff":
                    rule.Condition.Keyword = KeywordField(c, "keyword", where + ".condition");
                    break;
                case "round_start_buff_stack_equals":
                    rule.Condition.Keyword = KeywordField(c, "keyword", where + ".condition");
                    JVal sv = c.Get("stack");
                    int stack;
                    if (sv == null || !sv.TryInt(out stack) || stack < 0 || stack > 999)
                        throw new FormatException(where + ".condition.stack 必须是 0–999 的整数");
                    rule.Condition.Stack = stack;
                    break;
                case "round_end_buff_transition":
                    rule.Condition.Keyword = KeywordField(c, "keyword", where + ".condition");
                    rule.Condition.FromKeyword = KeywordField(c, "from_keyword", where + ".condition");
                    if (rule.Condition.Keyword == rule.Condition.FromKeyword)
                        throw new FormatException(where + ".condition 的 keyword 与 from_keyword 不能相同");
                    break;
                case "skill_use":
                    JVal sk = c.Get("skill_id");
                    long skill;
                    if (sk == null || !sk.TryLong(out skill) || skill <= 0 || skill > 9000000000000000L)
                        throw new FormatException(where + ".condition.skill_id 必须是正整数");
                    rule.Condition.SkillId = skill;
                    OptionalString(c, "skill_name", out rule.Condition.SkillName, where + ".condition");
                    OptionalString(c, "mode", out rule.Condition.SkillMode, where + ".condition");
                    if (string.IsNullOrEmpty(rule.Condition.SkillMode)) rule.Condition.SkillMode = "skill_only";
                    if (rule.Condition.SkillMode != "skill_only" && rule.Condition.SkillMode != "battle" &&
                        rule.Condition.SkillMode != "coin_only")
                        throw new FormatException(where + ".condition.mode 只能是 \"skill_only\"（技能期间）、\"battle\"（本场保持）或 \"coin_only\"（仅指定硬币，需 coin_index）");
                    JVal cv = c.Get("coin_index");
                    if (cv != null)
                    {
                        int coin;
                        if (!cv.TryInt(out coin) || coin < 0 || coin > 31)
                            throw new FormatException(where + ".condition.coin_index 必须是 0–31 的整数（0 = 第一枚硬币；省略 = 任意硬币/第一次开始）");
                        rule.Condition.CoinIndex = coin;
                    }
                    if (rule.Condition.SkillMode == "coin_only" && rule.Condition.CoinIndex < 0)
                        throw new FormatException(where + ".condition.mode=coin_only 必须同时设置 coin_index");
                    break;
                case "always":
                    break;
            }

            rule.TargetMap = RequiredString(r, "target_map", where);
            if (!IsValidMapTarget(rule.TargetMap))
                throw new FormatException(where + ".target_map 必须是不带 BattleMapPreset_ 前缀的地图 preset 名，或以 !custom_ 开头的本地自定义背景名（1–95 个 ASCII 字符）");
            JVal mv = r.Get("map_size");
            if (mv != null)
            {
                double ms;
                if (!mv.TryDouble(out ms) || double.IsNaN(ms) || ms < 0 || ms > 1000)
                    throw new FormatException(where + ".map_size 必须是 0–1000 的数字");
                rule.MapSize = ms;
            }
            JVal pc = r.Get("preserve_camera");
            if (pc != null)
            {
                if (pc.Kind != JKind.Bool) throw new FormatException(where + ".preserve_camera 必须是 true/false");
                rule.PreserveCamera = pc.BoolValue;
            }
            return rule;
        }

        private static string KeywordField(JVal obj, string key, string where)
        {
            JVal v = obj.Get(key);
            if (v == null || v.Kind != JKind.String || !Keyword.IsMatch(v.StringValue))
                throw new FormatException(where + "." + key + " 必须是 BUFF_UNIQUE_KEYWORD 的合法 ASCII 成员名");
            return v.StringValue;
        }

        public string ToJson()
        {
            JVal root = JVal.Obj();
            root.Set("schema_version", JVal.Num(SchemaVersion));
            JVal arr = JVal.Arr();
            foreach (SwitchRule r in Rules)
            {
                JVal ro = JVal.Obj();
                ro.Set("id", JVal.Str(r.Id));
                ro.Set("enabled", JVal.Bool(r.Enabled));
                ro.Set("priority", JVal.Num(r.Priority));
                ro.Set("personality_id", JVal.Num(r.PersonalityId));
                ro.Set("personality_name", JVal.Str(r.PersonalityName ?? ""));
                JVal co = JVal.Obj();
                co.Set("type", JVal.Str(r.Condition.Type));
                if (!string.IsNullOrEmpty(r.Condition.DisplayName)) co.Set("display_name", JVal.Str(r.Condition.DisplayName));
                if (!string.IsNullOrEmpty(r.Condition.Keyword)) co.Set("keyword", JVal.Str(r.Condition.Keyword));
                if (!string.IsNullOrEmpty(r.Condition.FromKeyword)) co.Set("from_keyword", JVal.Str(r.Condition.FromKeyword));
                if (r.Condition.Type == "round_start_buff_stack_equals") co.Set("stack", JVal.Num(r.Condition.Stack));
                if (r.Condition.Type == "skill_use")
                {
                    co.Set("skill_id", JVal.Num(r.Condition.SkillId));
                    co.Set("mode", JVal.Str(string.IsNullOrEmpty(r.Condition.SkillMode) ? "skill_only" : r.Condition.SkillMode));
                    if (r.Condition.CoinIndex >= 0) co.Set("coin_index", JVal.Num(r.Condition.CoinIndex));
                    if (!string.IsNullOrEmpty(r.Condition.SkillName)) co.Set("skill_name", JVal.Str(r.Condition.SkillName));
                }
                ro.Set("condition", co);
                ro.Set("target_map", JVal.Str(r.TargetMap));
                ro.Set("map_size", JVal.Num(r.MapSize));
                ro.Set("preserve_camera", JVal.Bool(r.PreserveCamera));
                arr.Add(ro);
            }
            root.Set("rules", arr);
            return root.Pretty() + "\r\n";
        }
    }

    internal static class SettingsStore
    {
        private static readonly Regex HexColor = new Regex(".*", RegexOptions.CultureInvariant);

        public static AppConfig LoadOrCreate(string path)
        {
            if (!File.Exists(path))
            {
                AppConfig defaults = new AppConfig();
                Save(path, defaults);
                return defaults;
            }
            JVal root;
            try { root = JVal.Parse(File.ReadAllText(path)); }
            catch (Exception ex) { throw new FormatException("config.json 解析失败：" + ex.Message); }
            if (root.Kind != JKind.Object) throw new FormatException("config.json 顶层必须是对象");
            AppConfig c = new AppConfig();
            c.Enable = Bool(root, "enable", c.Enable);
            c.AutoInject = Bool(root, "auto_inject", c.AutoInject);
            c.ReloadOnChange = Bool(root, "reload_on_change", c.ReloadOnChange);
            c.LogSkills = Bool(root, "log_skills", c.LogSkills);
            c.MinimizeToTray = Bool(root, "minimize_to_tray", c.MinimizeToTray);
            c.PollMs = Int(root, "poll_ms", c.PollMs, 200, 5000);
            c.NativePollMs = Int(root, "native_poll_ms", c.NativePollMs, 0, 5000);
            c.ReleaseHoldMs = Int(root, "release_hold_ms", c.ReleaseHoldMs, 0, 10000);
            c.FadeOutMs = AppConfig.NormalizeFadeMs(Int(root, "fade_out_ms", c.FadeOutMs, 0, 5000));
            c.FadeInMs = AppConfig.NormalizeFadeMs(Int(root, "fade_in_ms", c.FadeInMs, 0, 5000));
            return c;
        }

        private static bool Bool(JVal root, string key, bool fallback)
        {
            JVal v = root.Get(key);
            if (v == null) return fallback;
            if (v.Kind != JKind.Bool) throw new FormatException("config.json 的 " + key + " 必须是 true/false");
            return v.BoolValue;
        }

        private static int Int(JVal root, string key, int fallback, int min, int max)
        {
            JVal v = root.Get(key);
            if (v == null) return fallback;
            int n;
            if (!v.TryInt(out n) || n < min || n > max)
                throw new FormatException(string.Format("config.json 的 {0} 必须是 {1}–{2} 的整数", key, min, max));
            return n;
        }

        public static void Save(string path, AppConfig c)
        {
            JVal root = JVal.Obj();
            root.Set("schema_version", JVal.Num(1));
            root.Set("enable", JVal.Bool(c.Enable));
            root.Set("auto_inject", JVal.Bool(c.AutoInject));
            root.Set("poll_ms", JVal.Num(c.PollMs));
            root.Set("native_poll_ms", JVal.Num(c.NativePollMs));
            root.Set("release_hold_ms", JVal.Num(c.ReleaseHoldMs));
            root.Set("fade_out_ms", JVal.Num(AppConfig.NormalizeFadeMs(c.FadeOutMs)));
            root.Set("fade_in_ms", JVal.Num(AppConfig.NormalizeFadeMs(c.FadeInMs)));
            root.Set("reload_on_change", JVal.Bool(c.ReloadOnChange));
            root.Set("log_skills", JVal.Bool(c.LogSkills));
            root.Set("minimize_to_tray", JVal.Bool(c.MinimizeToTray));
            WriteAtomic(path, root.Pretty() + "\r\n");
        }

        public static void WriteAtomic(string path, string text)
        {
            string tmp = path + ".tmp." + System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture);
            UTF8Encoding enc = new UTF8Encoding(false);
            File.WriteAllText(tmp, text, enc);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Copy(tmp, path, true); } finally { try { File.Delete(tmp); } catch { } }
            }
        }

        public static int WriteRuntime(string path, RuleDoc doc, AppConfig c)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("version=2\n");
            sb.Append("enabled=").Append(c.Enable ? 1 : 0).Append('\n');
            sb.Append("poll_ms=").Append(c.NativePollMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("release_hold_ms=").Append(c.ReleaseHoldMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("fade_out_ms=").Append(AppConfig.NormalizeFadeMs(c.FadeOutMs).ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("fade_in_ms=").Append(AppConfig.NormalizeFadeMs(c.FadeInMs).ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("log_skills=").Append(c.LogSkills ? 1 : 0).Append('\n');
            int active = 0;
            foreach (SwitchRule r in doc.Rules)
            {
                if (!r.Enabled) continue;
                string keyword = "";
                string from = "";
                int stack = 0;
                long skill = 0;
                int coin = -1;
                string skill_mode = "";
                switch (r.Condition.Type)
                {
                    case "has_active_buff":
                    case "round_start_buff_stack_equals":
                    case "round_start_without_buff":
                        keyword = r.Condition.Keyword;
                        if (r.Condition.Type == "round_start_buff_stack_equals") stack = r.Condition.Stack;
                        break;
                    case "round_end_buff_transition":
                        keyword = r.Condition.Keyword;
                        from = r.Condition.FromKeyword;
                        break;
                    case "skill_use":
                        skill = r.Condition.SkillId;
                        skill_mode = string.IsNullOrEmpty(r.Condition.SkillMode) ? "skill_only" : r.Condition.SkillMode;
                        coin = r.Condition.CoinIndex;
                        break;
                }
                sb.Append("rule\t")
                  .Append(r.Id).Append('\t')
                  .Append(r.Priority.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(r.PersonalityId.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(r.Condition.Type).Append('\t')
                  .Append(keyword).Append('\t')
                  .Append(from).Append('\t')
                  .Append(stack.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(skill.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(r.TargetMap).Append('\t')
                  .Append(r.MapSize.ToString("0.###", CultureInfo.InvariantCulture)).Append('\t')
                  .Append(r.PreserveCamera ? "1" : "0").Append('\t')
                  .Append(skill_mode).Append('\t')
                  .Append(coin.ToString(CultureInfo.InvariantCulture)).Append('\n');
                active++;
            }
            WriteAtomic(path, sb.ToString());
            return active;
        }
    }
}
