# BattleSceneSwitch 2.1.0 源码说明

**作者：DrGold金玉** · MIT License（见 [LICENSE](../LICENSE)）

## 目录

```text
源码/
  build.ps1                  构建原生 DLL 与 WinForms 控制面板
  src/
    battlesceneswitch.c      原生插件：IL2CPP 接口、规则评估、背景/淡化
    il2cpp_api_names.h       234 个标准 IL2CPP C API 名称（LoadIl2CPP 顺序）
    Program.cs               WinForms 入口 / 单实例
    MainForm.cs              四个页面的控制面板
    AppData.cs               设置 / 规则模型 / 校验 / runtime TSV
    Json.cs                  自用 JSON 解析、格式化
    NativeBridge.cs          注入、模块查询、日志读取
    third_party/minhook/     MinHook + HDE（BSD-2-Clause）
  tests/
    TestHarness.cs           规则 / 自定义背景 / 配置测试
```

## 原生插件

### 初始化顺序

1. DllMain(attached) 只启动 worker 线程；worker 等待 IL2CPP domain/线程就绪。
   - **2026-12-24 游戏更新适配**：GameAssembly.dll 的 234 个 IL2CPP C API 导出名被随机化成 11 字符；旧的
     按名 `GetProcAddress("il2cpp_domain_get")` 会返回空，日志停在“IL2CPP 域尚未就绪”。现在 worker 调用
     `resolve_obfuscated_il2cpp_exports()`：读内存中的 `UnityPlayer.dll` 映像，扫描 `UnityMain` 的第一个 CALL
     目标，在其中按 LEA 字符串找到含 `il2cpp_data` 的调用目标，再取 `LoadIl2CPP`（其 callees[1]）；按指令顺序
     收集 LoadIl2CPP 及 callee 中的 11 字符 LEA 字符串（去重）必须恰好 234 个。它与
     `il2cpp_api_names.h` 的标准名数组按下标对应，`il2cpp_api_ptr(name)` 再用混淆名 `GetProcAddress`；
     旧版仍可按原名回退。没有硬编码 RVA。`g_il2cpp_obf_names` 只在启动时解析一次。
2. 解析类：`StageController`、`BattleMapManager`、`BattleMapPreset`、`BattleObjectManager`、`BattleUnitModel`、
   `UnitModel`、`BattleUnitModel_Ally`、`BuffDetail`、`BUFF_UNIQUE_KEYWORD`、`BattleSkillViewer`、`BattleActionModel`，
   以及 UnityEngine：`GameObject`、`Transform`、`SpriteRenderer`、`Sprite`、`Texture2D`、`Object`、`Component`、`Renderer`。
3. 字段偏移通过 `field_of` / `offset_of_field` 取得；类、方法、字段缺失时写日志并在装钩前中止。
4. 解析所有必需方法后，`init_custom_background_support` 取 Unity 精灵/纹理/渲染接口，
   `init_global_manager_support` 取 `GlobalGameManager.FixedUpdate`。随后 `MH_CreateHook` 安装 6 个钩子，
   最后置 `g_ready=1` 并记录 `READY：初始化完成，6 个钩子已启用`。
5. 主钩子 `hooked_late_update` 调原 `BattleMapManager.LateUpdate` 后：
   `g_last_late_update_tick=GetTickCount()` → `g_busy` 进入 → `advance_crossfade(now)` → 退出/查询/热重载处理 →
   阶段检测 → `run_evaluation()`。`g_busy` 用 InterlockedCompareExchange 防止钩子重入。
6. 其它钩子只在 `g_ready && g_enabled` 下工作；异常调用 `invoke_ref` 会记录异常类型与 `get_Message`。

### 6 个钩子

| 目标 | 作用 |
|---|---|
| `BattleMapManager.LateUpdate` | 主循环：淡入淡出推进、阶段检测、条件评估/切换、热重载、退出请求、地图查询 |
| `StageController.OnEndRound` | `round_end_buff_transition`：同单位本回合见过 from，回合结束激活 to |
| `BattleSkillViewer.StartSkillAction` | 读取 curSkillID/coinIndex/origin，设置 skill_use 命中 |
| `BattleSkillViewer.EndSkillAction` | 硬币结束：清 coin_only；只有最后一枚才清非持久 skill_only，中间硬币继续 |
| `BattleSkillViewer.EndViewer` | 清与当前 viewer 匹配的技能条件 |
| `GlobalGameManager.FixedUpdate` | 菜单/非战斗处理 `shutdown.request`；战斗帧停 >1s 且 active≥0 时按菜单残留状态清理后卸载 |

### 条件与目标选择

条件：`always`、`has_active_buff`、`round_start_buff_stack_equals`、`round_start_without_buff`、
`round_end_buff_transition`、`skill_use`（`skill_only`/`battle`/`coin_only`，0 起始 coin_index 可选 -1 表示不限）。
每 `poll_ms`（0=每帧；用 g_last_tick 节流）评估：

- **条件释放规则**：`always` 始终 live；`skill_use` 按 mode 生命周期；`has_active_buff` 每次轮询现场判定；`round_start_buff_stack_equals` / `round_start_without_buff` 在回合开始置位，但之后每轮询复检当前 Buff 状态，不满足即把 `g_round_match=0`（本回合不重触发，下回合重新判定）；`round_end_buff_transition` 在 OnEndRound 事件置位后，只要没有任何匹配友方拥有 keyword 即把 `g_transition_match=0`，新回合不再自动清。失效后统一按 active 失效流程等待 `release_hold_ms` 再切换。
- active 仍 live 时，只有 priority 严格更高的 live 候选才可覆盖。
- 无 active 时取 priority 最大（同级先序）的 live 候选。
- **持久条件候选延迟**：`rule_is_persistent_candidate(i)` 对 `skill_use` 只有 `skill_persistent`（mode=battle）为真；其他条件（always、has_active_buff、round_start_*、round_end_buff_transition）都返回真。不再有时间窗口、计数或 g_last_switch_tick。run_evaluation 若 g_persistent_delay_until 未到期，从候选中跳过所有持久型候选；若 best 持久型且 best != g_active_rule 且 !g_persistent_delay_done，设 until=now+PERSISTENT_DELAY_MS(250)、写 `fallback guard：当前最佳候选为持久条件背景，暂缓切换 250 ms` 并 return。到期后设 g_persistent_delay_done=1 允许这一次候选。成功 acquire/release 时 reset_persistent_delay_state() 清 until 与 done；新战斗也清。等待期间 current 失效且仅 suppressed_fallback live 时直接 return，不 release base；临时技能候选仍可立即切换。
- active 失效累计满 `release_hold_ms`：
  * 有 live 候选 → **direct handoff**：`acquire_rule(best)`，不先恢复 base；
  * 无 live 候选 → `release_active()`：`ChangeMap(base_map, ..., preserve_camera=0)`，写 RELEASED；全部失效回 base 或 mode1 settle 回 base 都用 preserve_camera=0。
- 首次锁定记录 `g_base_map=StageController._currentMapName`、`g_base_size=BattleMapManager._currentMapSize`。
- 目标 `map_size=0` 时用 `TryGetCurrentWaveJsonMapSize` 正数或交给 preset 默认。
- 失败设 `g_retry_after=now+5000`；冷却期（g_retry_after 非0）不先做淡化/重试避免闪屏。
- `g_IsMapTransitioning` 为 true 时主评估跳过，等待游戏自己的换图完成。
- 新战斗 / 舞台失效清 active/base 与匹配数组；跨 stageModel 重置所有状态。

### 背景切换与 alpha 交叉淡化（2.1.0 当前实现）

关键变量：`g_xfade_requested/mode/duration/out_duration/in_duration/active/start`；`g_fade_resume_at` 在动画期间阻止评估；
`g_xfade_old_*` 保存 custom→custom 的旧层。`fade_begin_out(type,rule,now)` 只设置 `g_fade_pending`
（`g_fade_switch_at=now` 立即待执行）并标记是否交叉淡化，不再经过黑幕 GlobalFadeEffect（相关旧代码已删除）。

- **mode 1 官方→自定义**：show_custom_background 后新层 SpriteRenderer alpha 置0，旧官方地图保持；每帧
  `advance_crossfade()` 按 `in_p = elapsed/fade_in_ms` 设新层 alpha；完成后 alpha1，才 `hide_original_map_visual(manager)`。这一方向只有新层渐显，out_duration=0（不使用淡出时长）。
- **mode 2 自定义→官方**：`acquire_rule` 先 `restore_original_map_visual()`（当前旧官方目标）并 ChangeMap；`fade_begin_in` 在 ChangeMap 后立即调用 FinishMapTransition()（避免游戏自带转场和建筑/背景不同步），再按 `out_p = elapsed/fade_out_ms` 将旧 custom alpha 1→0；完成后 hide_custom_background() 销毁旧自定义层。这一方向只有旧层渐隐，in_duration=0。
- **mode 3 官方→官方**：切换前 GetCurrentMapPreset→GetSpriteRenderers 保存旧 renderer；ChangeMap 后立即
  FinishMapTransition() 结束游戏自带转场，再抓新 renderer；旧 alpha `1-out_p`、新 alpha `in_p`，各自计时。完成时 new=1，old=1 并
  SetActive(false)。新旧相同/拿不到 renderer 则跳过。注意 mode3 依赖 GetSpriteRenderers；该 API 对某些
  Cp9 地图返回空时不会 alpha（退回游戏原生），官方→自定义/自定义→官方仍是全 alpha。
- **自定义→自定义**：show_custom_background 在 g_xfade_requested 时先把旧层移入 g_xfade_old_objects/renderers，
  再创建新层；旧层 alpha `1-out_p`、新层 alpha `in_p`（同一过渡各自计时），全部完成后销毁旧层。
- **base settle / 镜头复位**：`fade_begin_out` 在 `mode==1 && !old_custom` 设 g_xfade_settle_to_base。mode1 完成时，在 custom alpha=1 的同一帧 `change_map_to(base_map,base_size,preserve_camera=0)` + Finish，再 hide_original_map_visual，静默恢复 BattleMapManager 的地图尺寸与镜头范围；release_active 回 base 同样 preserve_camera=0。
- **时长（2.1.0 淡出/淡入独立）**：`fade_effective_ms` 仅把 >5000 的值夹到 5000。`g_xfade_out_duration`=fade_out_ms、`g_xfade_in_duration`=fade_in_ms，同一过渡从 `g_xfade_start` 同时开始，各自按 `elapsed / duration` 计算 out_p/in_p；`g_xfade_duration=max(out,in)` 只是整体调度/`g_fade_resume_at` 窗口。官方→自定义仅 in；自定义→官方仅 out；官方↔官方与自定义↔自定义两侧都用。两边都为 0 时 `fade_begin_out` 返回0、直接切换。`advance_crossfade` 在两边都完成后收尾；`fade_begin_in` 启动时调一次 `advance_crossfade(now)` 把零时长一侧立即置位。取消/完成清三项 duration。
  `fade_begin_in` 必须先 `now=GetTickCount()`（不能在耗时操作前采样旧 now）再设 `g_xfade_start` 与
  `g_fade_resume_at`，并保留 `g_xfade_mode/duration/out_duration/in_duration`（2.0.0 曾漏写回导致 progress=1 无淡化）。
- **alpha 读回**：`SpriteRenderer.set_color` 设 `Color(1,1,1,alpha)`，`get_color`/`p_object_unbox` 回读；
  `crossfade progress` 日志每 25% 记录 elapsed、out_progress、in_progress、computed_alpha / old_alpha / new_alpha，
  以及回读的 `custom_renderer_color_alpha` / `new_renderer_color_alpha`；用于确认两条时间线各自生效。

### 隐藏当前官方地图

`hide_original_map_visual(manager)`：
1. `GetCurrentMapPreset()` → `preset.get_gameObject()`。
2. `Component.GetComponentsInChildren(Type=UnityEngine.Renderer, includeInactive=true)` → 数组遍历（szarray 长度 offset0x18，元素0x20）。
3. 保存每个 `Renderer.get_enabled` 到 g_hidden_map_enabled[]，enabled 的 `Renderer.set_enabled(false)`。
   保留 GameObject 激活（避免停用根导致事件框背景空白）。
4. 没有 Renderer 时回退 `GameObject.SetActive(false)`（g_hidden_map_by_go=1）。仅此回退在 restore 时 SetActive(true)。
`restore_original_map_visual()`：按原 enabled 标记逐个 set_enabled(true)（不启用原本 disabled 的）；
或按 by_go 回退 SetActive(true)；然后清 g_hidden_map_go/count。

**重要**：`acquire_rule` 的官方目标分支在 `change_map_to` 前**无条件** `restore_original_map_visual()`（即使
正在 crossfade，custom 仍覆盖）。否则旧目标的 alpha0/停用状态留在地图缓存，快速来回切复用缓存时黑屏/残留。
舞台重置分支把 g_hidden_map_go/count 清空，避免访问已销毁对象。`g_hide_original_retry` 在隐藏失败时每帧重试。

### 自定义背景

- `CustomMaps.cs`：Inspect 校验单 JSON（`Name` = `!custom_`开头 ASCII；Walls/Floors 的 Image 必须是
  同目录/安全路径的 png/jpg/jpeg；Position/Rotation/Scale 3 数）；Import 复制 JSON+引用图片到
  `custom_backgrounds/<Name>/`，用 System.Drawing 解 RGBA 写 `layer_<n>.raw` + `layout.tsv`。
- 原生 `show_custom_background`：解析 `layout.tsv`；对每层：
  `Texture2D(width,height,TextureFormat.RGBA32,mipChain=false)` 4参 ctor（2参在 Unity6 默认带 mip，raw 只有顶层会
  `LoadRawTextureData not enough data`）→ LoadRawTextureData(IntPtr,int) → Apply → Sprite.Create →
  new GameObject(原 Name) → AddComponent(SpriteRenderer) → set_sprite → Transform pos/euler/localScale。
  `g_custom_objects[]` / `g_custom_renderers[]` 保存，最多48层；失败则 hide 全部已建层并稍后重试。
- 切到 custom 用 alpha 层隐藏官方图；切回官方、release、舞台结束等会 hide custom 并恢复原 Renderer / base。

### 热重载与退出

- 控制面板写 `rules.json` + `runtime_rules.tsv`；原生约500ms看文件修改时间/大小变更，在游戏线程 `load_runtime_rules`。
  解析失败保留旧配置并记日志；关闭总开关时释放 active；规则变化清瞬时标志再评估。
- `runtime_rules.tsv` 契约：`version=2`、enabled、poll_ms、release_hold_ms、fade_out_ms、fade_in_ms、log_skills，
  每行 `rule<TAB>id<TAB>priority<TAB>personality_id<TAB>condition<TAB>keyword<TAB>from_keyword<TAB>stack<TAB>skill_id<TAB>target_map<TAB>map_size<TAB>preserve_camera<TAB>skill_mode<TAB>coin_index`。
  仅写 enabled=true；最多32；旧12/13列兼容。原文件在 native 下只读自己的 runtime/log。
- 退出：控制面板写 `shutdown.request` 等 `shutdown.ready` 最多8s；原生 `try_plugin_shutdown(manager)`
  先 cancel_fade_state、active 则 release 恢复 base，再 `MH_DisableHook(MH_ALL_HOOKS)`、`MH_Uninitialize`、
  写 ready、关闭日志，之后宿主 remote FreeLibrary 并确认模块消失。失败撤销请求不会自废 DLL。
- `hooked_global_fixed_update` 收到 shutdown 时若 active 且距 `g_last_late_update_tick` ≥1s（菜单中 LateUpdate 停），
  按菜单清理 custom/残留状态后调用 `try_plugin_shutdown(NULL)`；如果最近有 LateUpdate（仍战斗）交给它处理。
- 若超时/跨副本 etc，宿主日志在 loader.log；已加载 dll 实际路径与当前 exe 目录不一致会显示“其他副本”并拒绝卸载。

### 原生安全边界

- 只读游戏内存字段；只写插件自己的 runtime/log 与临时 map_query 文件。
- 唯一的跨进程内存写来自宿主注入时 WriteProcessMemory 写 DLL 路径、CreateRemoteThread LoadLibraryW。
- 所有 managed 调用检查异常对象并写 `exception_type` / `exception_message`；失败不冒充成功。
- 不触碰反作弊、不联网、不改游戏本体文件/存档。

## 控制面板（C#）

- `MainForm` 深色自绘界面、四页切换；状态卡、最近事件、实时日志；默认 1000ms Timer 检查进程/模块/日志修改。
- 自动注入：只等窗口出现 + GameAssembly 已加载（启动≥20s兜底），每次6s重试；超时等待原生 worker 约10分钟。
- 识别其他副本：用 NativeBridge 读取实际加载模块路径，非当前目录则红字“其他副本”，不改其 runtime。
- 规则页：校验/格式化/保存并应用/重载；模板只含中文占位，不预填实测值；
  缺失/无效 rules.json会备份 `.invalid.bak` 并生成默认占位规则、runtime 写0条。
- 设置页：enable/autoinject/ reload_on_change/log_skills/minimize_to_tray/poll_ms/native_poll_ms/release_hold_ms/
  fade_out_ms/fade_in_ms；保存即重写 runtime；2.1.0 起不再归整六档，NumericUpDown 上下限为 0–5000，步进 10ms。
- 自定义背景导入按钮：确认授权风险→选择文件夹→Inspect→Import 并显示名字复制到剪贴板。
- 托盘、单实例、退出：仅一个互斥体实例；关闭X依 minimize_to_tray 隐藏或走卸载；
  退出失败弹窗不关闭窗口，clears text etc.
- 地图查询：状态页按钮写 map_query.request，等 map_query.result（超时给提示）；只读当前地图名。
- 日志：刷新时把 log中的 \n 换行，最近事件描述用中文摘要。

## 构建与测试

在 `BattleSceneSwitch` 目录运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\源码\build.ps1
.\源码\tests\TestHarness.exe .
```

build.ps1 使用 `工具\.venv\Scripts\python.exe -m ziglang cc` 编译原生（-O2 -s，含 MinHook）并用
`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (/codepage:65001 /platform:x64 /target:winexe /optimize+ /warn:4)
编 C# 到项目根。TestHarness 覆盖：rules schema/默认占位、条件枚举/非法字段校验、custom map 导入路径/布局/raw、
config 范围与自定义 fade 值保留（250/1999）、runtime TSV 契约。最新：`ALL TESTS PASSED`。

## 许可证

原创代码 MIT（根目录 LICENSE）；third_party/minhook 是 MinHook/HDE 未改动 BSD-2-Clause 副本，许可见
third_party/minhook/LICENSE.txt 与根目录 THIRD_PARTY_LICENSES.txt。
