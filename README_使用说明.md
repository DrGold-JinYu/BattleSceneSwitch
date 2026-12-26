# BattleSceneSwitch 2.1.0 使用说明

> 边狱公司（Limbus Company）本地背景切换插件：满足条件时切换战斗背景，条件失效后直接切到下一个仍成立的背景，全部失效时恢复原战斗背景。
>
> 作者：DrGold金玉　版本：2.1.0　适配：Unity 6000.3.12f1 / IL2CPP metadata v39 / GameAssembly 2026-12-24
>
> 当前版本为 2.1.0

## 目录

- [安全边界](#安全边界) · [功能概览](#210-功能概览) · [文件清单](#文件清单) · [快速使用](#快速使用)
- [控制面板](#控制面板) · [rules.json](#rulesjson) · [自定义背景（本地）](#自定义背景本地)
- [交叉淡化与背景隐藏（当前实现）](#交叉淡化与背景隐藏当前实现) · [config.json](#configjson) · [日志排查](#日志排查) · [重新构建与测试](#重新构建与测试) · [版本与哈希](#版本与哈希2026-12-26)

## 安全边界

- 仅在本机进程中读取游戏状态并调用游戏自己的 `BattleMapManager`、`StageController`、`BattleSkillViewer` 接口；**不修改游戏本体文件、存档、资源包、网络数据、伤害、掉落、体力或抽卡结果**。
- 自定义背景只在你确认后复制到本插件目录，所有处理都在本机完成，不联网。
- **不绕过反作弊、不隐藏自身、不做反检测**。客户端修改仍可能违反 Project Moon 的服务条款，**不能保证账号安全**；请只在能自行承担风险的离线/单人环境使用，不要在排名、联机、直播或主账号上使用。
- 需要自己合法拥有游戏与已下载资源；本包不含游戏贴图、地图、音频或脚本资源。
- 游戏更新后类/方法/字段可能不匹配，`logs/native.log` 会写 `class lookup failed`、`required method lookup failed` 或字段查找失败；退出游戏后不要强用旧 DLL。

更多说明见 [合规与风险.md](文档/合规与风险.md) 与 [参考与致谢.md](文档/参考与致谢.md)。

## 2.1.0 功能概览

- **条件驱动**：支持 Buff、回合开始、回合结束转化、技能释放（含指定硬币）和 always 规则；按 `priority` 取最高。除 `always` 与 `skill_use` 外，其余条件只要当前不再满足就经 `release_hold_ms` 释放。
- **适配 2026-12-24 游戏更新**：新版把 GameAssembly 的 IL2CPP C API 导出名混淆成随机 11 字符名称。插件启动时从 `UnityPlayer.dll` 的 `LoadIl2CPP` 读取 234 个名称顺序，恢复标准 API 映射，不依赖旧导出名或硬编码 RVA。
- **淡入淡出独立可调**：`fade_out_ms` 控制旧层渐隐，`fade_in_ms` 控制新层渐显；两者可各填 **0–5000 的任意整数毫秒**，同一过渡同时开始、各自独立计时。官方→自定义只用淡入；自定义→官方只用淡出；官方↔官方、自定义↔自定义两侧都用。0=该方向无淡化。

- **直接交接**：当前规则失效但还有其它 live 规则时，直接切到下一个背景，不先恢复原关卡背景；全部 live 规则都失效才恢复 base。
- **持久条件候选延迟**：本次评估的最佳候选若是持续保持型条件（`always`、Buff/回合类条件、或 `skill_use` 的 `mode=battle`），且它不是当前已锁定的规则，就暂缓 **0.25 秒**再切；不检查距上次切换的时间，也不记次数。暂缓期间保持上一张背景，`skill_only`/`coin_only` 等临时技能条件仍可立即切换；0.25 秒到期后允许一次候选，成功切换后复位。
- **全部切换 alpha 交叉淡化**：旧背景 alpha `1→0` 与新背景 `0→1` 在同一过渡中分别按 `fade_out_ms` / `fade_in_ms` 独立计时；默认淡出 150ms、淡入 450ms，可分别改为 0–5000 的任意整数。不再经过黑屏。
- **本地自定义背景**：`target_map` 可填 `!custom_...`；导入 JSON 与图片后在官方客户端本地创建 SpriteRenderer 图层，不联网。
- **隐藏原地图完整**：切到自定义背景后，原 `BattleMapPreset` 下所有 Renderer（SpriteRenderer、MeshRenderer 等）都被禁用，避免建筑残留；切回前先恢复，避免地图缓存留下 alpha0。
- **热重载**：保存 rules/config 后由 `runtime_rules.tsv` 在约 0.5s 内应用到已注入插件，无需重启游戏。
- **菜单可退出卸载**：战斗中由 `BattleMapManager.LateUpdate` 处理退出，非战斗菜单由 `GlobalGameManager.FixedUpdate` 处理；控制面板最多等 8 秒，超时会撤回请求并提示。
- **自定义背景/超时/闪退修复**：自定义背景使用 `Texture2D(width,height,TextureFormat.RGBA32,mipChain=false)` 创建；加载失败时 5 秒后重试且重试期间不闪屏。

## 文件清单

| 文件 | 作用 |
|---|---|
| `BattleSceneSwitch.exe` | WinForms 控制面板 + 64 位注入加载器 |
| `battlesceneswitch.dll` | 原生插件（MinHook + IL2CPP 运行时调用） |
| `config.json` | 设置文件（schema v1） |
| `rules.json` | 规则文件（schema v2） |
| `runtime_rules.tsv` | 控制面板生成的原生运行时文件，**不要手工编辑** |
| `map_query.request` / `map_query.result` | 查询当前地图名的临时文件，完成后自动清理 |
| `custom_backgrounds/` | 导入的自定义背景（layout.tsv / layer_*.raw）；不随包附带示例 |
| `README_使用说明.md` | 本文件 |
| `LICENSE`、`THIRD_PARTY_LICENSES.txt` | MIT 项目许可；MinHook 等第三方许可 |
| `logs/loader.log`、`logs/native.log` | 控制面板→注入日志、原生插件诊断日志；不随包附带历史日志 |
| `源码/` | C 原生源码、C# 控制面板、测试与 MinHook 源码 |
| `文档/` | 验证记录、证据、合规与风险、参考与致谢、公开分发说明 |

## 快速使用

1. 完整退出旧游戏进程，确保上一轮 DLL 不在进程里。
2. 双击 `BattleSceneSwitch.exe` 打开控制面板。默认 `enable`/`auto_inject` 为 true，检测到游戏窗口且 `GameAssembly.dll` 就绪后自动注入；也可以先开游戏，再开面板。
3. 进入普通战斗，在“状态总览”确认 **原生模块 = 已连接**。`logs/native.log` 出现 `READY：初始化完成，6 个钩子已启用` 表示原生初始化成功。
4. 首次安装的 `rules.json` 只有 1 条 `default_rule` 占位规则，关键字段为中文“请填写：…”。在“规则工坊”把 `personality_id`、`condition.skill_id`、`target_map` 换成实际值后点“校验”→“保存并应用”。
5. 查看技能 ID：在“运行设置”保持“记录每次技能释放”开启，放一次技能，再到日志中找 `skill observed：… actorOrigin=... skillID=...`。`10415` / `1041506` 只是历史示例，不是默认配置。
6. 退出并卸载：右键系统托盘图标→“退出并卸载 DLL”，或在“兼容与许可”页点同名按钮。它会先恢复原背景、解除全部钩子，再由控制面板远程 FreeLibrary；无需退出游戏。要彻底移除，退出游戏后删除整个程序文件夹即可。
7. 关闭窗口（X）默认只隐藏到托盘，插件继续运行；可在“运行设置”关闭 `minimize_to_tray`，让关闭窗口走卸载流程。第二次启动 EXE 会唤回已有窗口（单实例）。

## 控制面板

| 页面 | 内容 |
|---|---|
| **状态总览** | 游戏进程 / 原生模块 / 运行模式状态卡片、最近事件、立即注入/重连、打开日志目录；实时 `native.log` 查看器旁有“查询当前地图” |
| **规则工坊** | `rules.json` 编辑、校验/格式化/保存并应用/从磁盘重载；“条件速查”和“插入条件模板”两个标签页 |
| **运行设置** | 总开关、自动注入、外部变化自动应用、记录技能释放、关闭到托盘、加载器/原生轮询间隔、释放等待、淡化时长（两档）、保存并应用 |
| **兼容与许可** | 版本/适配环境、安全边界、钩子点、署名与许可、打开说明文档、“退出并卸载 DLL” |

## `rules.json`

顶层结构：`{"schema_version": 2, "rules": [ ... ]}`。

| 字段 | 必填 | 说明 |
|---|---|---|
| `id` | 是 | 1–47 个 ASCII 字母/数字/`_.:-`，文件内唯一 |
| `enabled` | 否 | 默认 true |
| `priority` | 否 | 0–1000000，越大越优先；同优先级取文件顺序 |
| `personality_id` | 否 | 我方单位 origin ID；0 = 任意友方 |
| `personality_name` | 否 | 仅供人读 |
| `condition` | 是 | 条件对象，见下表 |
| `target_map` | 是 | 普通地图 preset 名（不要带 `BattleMapPreset_` 前缀），或 `!custom_` 开头的本地背景名 |
| `map_size` | 否 | 0–1000；0 = 优先用当前波次 JSON 尺寸或地图 preset 默认；非零 = 强制该值 |
| `preserve_camera` | 否 | 默认 true；作为 ChangeMap 的 `isOnlyLoad` 传参 |

### 条件类型

| `type` | 额外字段 | 成立条件 / 持续时间 |
|---|---|---|
| `always` | 无 | 进入战斗可操作阶段后始终成立，直到离开战斗 |
| `has_active_buff` | `keyword`、可选 `display_name` | 存在人格匹配友方拥有该激活 Buff；不再有任何匹配友方拥有时经 `release_hold_ms` 释放 |
| `round_start_buff_stack_equals` | `keyword`、`stack` 0–999 | 回合开始时存在匹配友方的该 Buff 层数 == stack；之后不再有匹配友方满足时经 `release_hold_ms` 释放，本回合不再重触发，下一回合重新判定 |
| `round_start_without_buff` | `keyword` | 回合开始时存在匹配友方没有该 Buff；之后不再有匹配友方缺少该 Buff 时经 `release_hold_ms` 释放，下一回合重新判定 |
| `round_end_buff_transition` | `from_keyword`、`keyword`、可选 `display_name` | 同单位本回合曾拥有 from、回合结束回调时激活 to；之后不再有任何匹配友方拥有 keyword 时经 `release_hold_ms` 释放（新回合开始不自动清除） |
| `skill_use` | `skill_id`、`mode`（默认 skill_only）、可选 `coin_index` 0–31、可选 `skill_name` | 匹配友方开始该技能时成立；见下节 |

`keyword`/`from_keyword` 必须是游戏 `BUFF_UNIQUE_KEYWORD` 中实际存在的成员名；原生加载时会校验，不存在的规则报 `unknown BUFF_UNIQUE_KEYWORD ... rule skipped` 并跳过。

### `skill_use` 模式

- `skill_only`：从命中的硬币开始，保持到该技能最后一枚硬币结束，再经 `release_hold_ms` 后释放；中间硬币结束不清除。
- `battle`：触发后本场战斗一直保持；仍可被更高 priority 规则覆盖，直到下一场战斗/重载/关总开关。
- `coin_only`：必须设置 `coin_index`；只在指定硬币期间成立，该硬币的 `EndSkillAction` 时清除，经 `release_hold_ms` 释放。
- `coin_index`：0 起始，对应 StartSkillAction 的 coinIndex；省略或 -1 表示不限制，第一次技能开始即可命中。

### 优先级、直接交接与恢复

1. 每个评估时刻取所有 live 规则中 priority 最高者（同级按文件顺序）。
2. 无 active 时：如果不在失败重试冷却中，则捕获当前地图为 base 并 acquire 候选。
3. 有 active 时：只有更高 priority 的 live 候选能覆盖；同/低优先级不会覆盖。
4. 当前规则失效满 `release_hold_ms` 后：**如果还有 live 规则，直接 `direct handoff` 到它**，不先恢复 base；没有任何 live 规则时才 release 回初始 base 地图。
   - **持久条件候选延迟**：如果最佳候选属于“持续保持型”（`always`、`has_active_buff`、三个 `round_*` 条件、`round_end_buff_transition`，以及 `skill_use` 的 `mode=battle`），且不是当前已锁定规则，就先暂缓 0.25 秒。等待期间所有持续保持型候选都不参与选择，`skill_only` / `coin_only` 等临时技能条件命中仍可立即切换；0.25 秒到期后允许一次持续候选，成功切换后复位。当前锁定的就是该规则且仍 live 时不会重复延迟。
5. 新战斗/离开战斗会清空 active、base 与各匹配状态。
6. 失败后 5 秒重试；重试期间跳过交叉淡化，避免反复闪屏。

### 默认规则与自动恢复

随包 `rules.json` 只有 1 条 `default_rule` 中文占位规则（`skill_use` / `skill_only`，`personality_id=0`、`skill_id=0`）。占位未替换时校验拒绝，`runtime_rules.tsv` 为 0 条规则，不会触发。启动/重载发现 rules.json 缺失或无效时，会备份为 `rules.json.invalid.bak` 并生成默认占位；不会静默带着坏规则运行。

## 自定义背景（本地）

1. “规则工坊”→“导入自定义背景”，确认素材授权与客户端修改风险。
2. 选择含一个地图 JSON 与其引用图片的文件夹（JSON 字段：`Name` 必须 `!custom_` 开头，`Walls`/`Floors` 为对象数组，每项含 `Image` 和 `Position`/`Rotation`/`Scale`）。
3. 插件校验 JSON、路径边界（仅 png/jpg/jpeg，拒绝越界）后，把 JSON 和引用图复制到 `custom_backgrounds/<Name>/`，并生成 `layout.tsv` 与 `layer_*.raw`（RGBA）。
4. 导入成功只显示并把名称复制到剪贴板，**不会自动添加 always 规则**。在已有规则中把 `target_map` 设为该名称（如 `!custom_religion`），或手工插入模板后填写。
5. 显示：原生通过 UnityEngine GameObject/Transform/SpriteRenderer/Sprite/Texture2D 创建层；Unity 6 的 Texture2D 必须用 `Texture2D(width,height,TextureFormat.RGBA32,mipChain=false)`，否则 raw 大小与 mip 链不符会报 `LoadRawTextureData: not enough data`。图层对象名就是 JSON 原 Name。
6. 移除：让规则不再使用该名字，退出游戏后删除 `custom_backgrounds/<Name>/`。显示失败会写 `custom background` 开头日志并每 5 秒重试。
7. 自定义背景属于客户端修改，素材授权与风险自担，详见 `合规与风险.md`。

## 交叉淡化与背景隐藏（当前实现）

- **淡出与淡入独立计时**：`fade_out_ms` 控制旧层 alpha `1→0`，`fade_in_ms` 控制新层 alpha `0→1`；都可填写 **0–5000 的任意整数毫秒**并原样保留（不再归整到六档）。两者从同一时刻开始，过渡在两者都完成后收尾，不再把同一进度同时用于两边。
  - 官方→自定义：旧官方图是底图，只用 `fade_in_ms`；
  - 自定义→官方：新官方图在旧自定义层下方，只用 `fade_out_ms`；
  - 官方↔官方、自定义↔自定义：两侧同时渐隐/渐显，各用各自时长。
  - 对应方向填 0 时该方向无淡化；两边都为 0 时直接切换。名字是历史沿用，现在不是“先黑再回来”。
- **官方→自定义**：旧官方图保持在下面，新自定义 SpriteRenderer 的 alpha 0→1，完成后隐藏旧图。
- **自定义→官方**：新官方图在下层，旧自定义 alpha 1→0，完成后销毁旧层。
- **自定义→自定义**：旧层保留在 `g_xfade_old_*`，新层 0→1、旧层 1→0，完成销毁旧层。
- **官方→官方**：用 `BattleMapPreset.GetSpriteRenderers()` 抓旧图（保存原颜色）→ `ChangeMap`→立即 `FinishMapTransition()`→抓新图，旧 1→0、新 0→1；完成后新 alpha=1、旧 alpha=1 并 SetActive(false)；若拿不到 renderer 或新旧相同则跳过。
- 动画由 `advance_crossfade()` 在每次 `BattleMapManager.LateUpdate` 推进（不受 native_poll 节流），以 `GetTickCount()` 的真实毫秒计时。开始时间在耗时操作完成后才采样，不能拿旧 now。alpha 实测会回读确认。
- **隐藏原图**：`hide_original_map_visual()` 取 `Component.GetComponentsInChildren(Renderer, true)` 下全部 Renderer（含 MeshRenderer 等建筑），保存每项 enabled 后逐个 `set_enabled(false)`，保持 GameObject 激活；恢复时按记录启用。`GetSpriteRenderers()` 为空或完全没有 Renderer 时才回退 `GameObject.SetActive(false)`。
- **缓存地图复用**：切换官方目标前会先 `restore_original_map_visual()` **再** `change_map_to()`，即便正在 crossfade；这样地图缓存里不会留下 alpha0/未激活的旧图，避免再次使用时纯黑或残留。
- 官方→官方 alpha 目前只在 `GetSpriteRenderers()` 有数据时可用（拿不到就用游戏原生 ChangeMap）；没有对任意 MeshRenderer 做 alpha。
- **反闪与建筑物同步**：自定义→官方 在 ChangeMap 后立刻调用 `FinishMapTransition()`，不让游戏自带的屏幕转场叠在 alpha 淡化上（以前会在中间闪一下旧官方背景，建筑和其它对象也不跟随同一条淡化时间线）。官方→自定义结束后如果要回到底层，是在 custom 已经完全显现时才静默 `ChangeMap(base, preserve_camera=0)` 并立刻 Finish，再从 base 下隐藏 Renderer；该复位在完全不透明的自定义层下面完成。
- **镜头/地图尺寸复位**：完成“官方→自定义”的淡入后，会用 `base_map` 与 `base_size`、`preserve_camera=0` 静默复位 `BattleMapManager`，恢复原始地图尺寸与镜头范围（直接交接不再留下上一张官方目标的镜头缩放，导致“镜头拉很远、鼠标缩不回来”）。全部规则失效执行 `release_active` 时同样使用 `preserve_camera=0` 回 base。

- `native_poll_ms=0` 表示每个游戏帧评估；其他值按毫秒间隔节流。`release_hold_ms` 默认 2000。

## `config.json`

```json
{
  "schema_version": 1,
  "enable": true,
  "auto_inject": true,
  "poll_ms": 1000,
  "native_poll_ms": 120,
  "release_hold_ms": 2000,
  "fade_out_ms": 150,
  "fade_in_ms": 450,
  "reload_on_change": true,
  "log_skills": true,
  "minimize_to_tray": true
}
```

| 键 | 默认 | 范围 | 说明 |
|---|---:|---:|---|
| `enable` | true | bool | 总开关；关闭时写 enabled=0 并释放当前覆盖，仍保留 DLL 加载 |
| `auto_inject` | true | bool | 发现游戏就绪后自动注入 |
| `poll_ms` | 1000 | 200–5000 | 控制面板检查进程/日志的间隔 |
| `native_poll_ms` | 120 | 0–5000 | 原生评估间隔；0 = 每个游戏帧 |
| `release_hold_ms` | 2000 | 0–10000 | 条件失效后等待多久释放 |
| `fade_out_ms` | 150 | 0–5000 | 旧层渐隐时长，任意整数毫秒，独立于 fade_in；0=该方向无淡化 |
| `fade_in_ms` | 450 | 0–5000 | 新层渐显时长，任意整数毫秒，独立于 fade_out；0=该方向无淡化 |
| `reload_on_change` | true | bool | rules.json 外部修改后自动校验并应用 |
| `log_skills` | true | bool | 日志记录每次技能开始的 actorOrigin/skillID |
| `minimize_to_tray` | true | bool | 关闭窗口时隐藏到托盘；false 时关闭窗口走退出并卸载 DLL |

控制面板“保存设置并应用”会重写 config.json 与 runtime_rules.tsv；原生约每 0.5 s 检查运行时文件并在游戏线程重载。

## 日志排查

`logs/native.log` 关键行（每行保留关键词与中文说明，便于搜索）：

| 关键词 | 含义 |
|---|---|
| `READY：初始化完成，6 个钩子已启用` | 初始化成功；若为 `required method lookup failed` 表示类/方法不匹配，钩子未安装 |
| `runtime loaded` / `runtime reload` | 运行时规则载入 / 热重载生效 |
| `battle ready` / `new round` | 首次可操作阶段 / 新回合开始 |
| `skill observed` / `skill_use matched` | 技能开始 / 条件命中（带 actorOrigin、skillID、coinIndex） |
| `direct handoff` | active 失效后直接切到另一个 live 背景 |
| `higher-priority` | 更高优先级规则覆盖当前锁定 |
| `crossfade：准备/开始/...已完全显现/消失` | alpha 交叉淡化阶段 |
| `crossfade progress：... custom_renderer_color_alpha=...` | 进度与回读 alpha（用于验证动画真的在变） |
| `custom background：已隐藏原地图全部 Renderer ... count=N` | 已禁用原图全部 Renderer（含建筑） |
| `custom background：已恢复原地图全部 Renderer 启用 ...` | 切回官方目标前恢复隐藏的旧图 |
| `custom background：该官方目标 GetSpriteRenderers 为空，回退...` | 兼容特定地图的旧回退（当前全 Renderer 方案通常不走） |
| `base captured` / `LOCKED` / `RELEASED` | 记录 base、锁定、回初始 base |
| `[exit] 收到退出请求` / `钩子已解除` | 退出并卸载 DLL 流程 |
| `hide_original_map failed` / `custom background warning` | 需要查看的前置原因 |

`logs/loader.log` 记录 UI 启动、设置保存、注入、退出与卸载耗时。native.log 每次注入时重建（CREATE_ALWAYS）。

### 常见问题

**Q：注入成功但放技能不换图？** 确认总开关开启、占位规则已替换并通过校验；日志中 `skill observed` 的 actorOrigin/skillID 要与规则一致，角色为友方(`ally=1`)；看 `skill_use matched` 是否出现。

**Q：不知道 target_map？** 在战斗中确认“原生模块=已连接”，用状态页的“查询当前地图”复制当前 map preset 名（不要加 `BattleMapPreset_` 前缀）。未注入/未进战斗会明确提示。

**Q：改规则没反应？** 确认“保存并应用”的绿色提示，并在 native.log 找 `runtime reload`。原生约 0.5 秒检查一次。若改了总开关变 enabled=0，插件会暂停。

**Q：怎么彻底卸载？** 托盘右键“退出并卸载 DLL”或兼容与许可页按钮；控制面板先恢复当前背景、解除全部钩子、远程 FreeLibrary。若等不到回执（8 秒）会撤回请求并保持启用弹窗提示，不会留下失效钩子。退出游戏也能卸载。删除文件夹前先退出游戏。

**Q：关闭窗口后规则还在运作？** 默认关闭到托盘继续后台运行；双击托盘恢复窗口。可在设置取消 minimize_to_tray，或真正退出并卸载。

**Q：多次双击会开多个面板吗？** 不会，单实例互斥量会把已有窗口唤回前台，第二进程立即退出。

### 可调常量（源码级）

`PERSISTENT_DELAY_MS`（默认 250）在 `源码/src/battlesceneswitch.c` 顶部，不是 `config.json` 设置；延迟无额外时间窗口或次数条件。

## 重新构建与测试

需要 64 位 Windows、.NET Framework 4.x 的 csc.exe，以及带 ziglang 的 Python（工作区：`工具\.venv\Scripts\python.exe`）。

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\源码\build.ps1
.\源码\tests\TestHarness.exe .
```

产物写到程序目录的 `battlesceneswitch.dll` 与 `BattleSceneSwitch.exe`。详情见 [源码说明](源码/README_源码说明.md)。

## 版本与哈希（2026-12-26）

| 文件 | 大小 | SHA-256 |
|---|---:|---|
| `battlesceneswitch.dll` | 155,648 B | `6987D30BEC3377C530E23BECA5E9EA6AD7ABAD96336A1F209FC8D5D9F87ACB00` |
| `BattleSceneSwitch.exe` | 95,232 B | `04128A4AFA183A62EF74C360ADF4F56B8BFFC83C23B2995C8EB701EC4B77FC45` |

验证环境：Unity 6000.3.12f1，GameAssembly.dll 2026-12-24（Steam buildid 27565855），SHA-256 `B3CEB74B9B349D691272F5B8456AAC02EAEA2859C9DD50C7720BAC4905EA59A1`，IL2CPP metadata v39。