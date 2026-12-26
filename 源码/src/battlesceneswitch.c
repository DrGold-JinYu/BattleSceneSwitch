#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>
#include "MinHook.h"
#include "il2cpp_api_names.h"

/*
 * BattleSceneSwitch 2.1.0 — author: DrGold金玉
 *
 * Local, condition-driven battle background switching for Limbus Company.
 * It reads IL2CPP metadata at runtime and installs a small set of detours:
 *   - BattleMapManager.LateUpdate       main poll / map lock arbitration
 *   - StageController.OnEndRound        round-end buff transition check
 *   - BattleSkillViewer.StartSkillAction / EndSkillAction / EndViewer
 *   - GlobalGameManager.FixedUpdate     menu shutdown handling
 *
 * Nothing in the game installation is modified.  The host writes a small
 * validated runtime file; this module watches it and reloads without reinject.
 */

#define MAX_RULES 32
#define MAX_SEEN_UNITS 256
#define DEFAULT_POLL_MS 120
#define DEFAULT_RELEASE_HOLD_MS 2000
#define DEFAULT_FADE_OUT_MS 150
#define DEFAULT_FADE_IN_MS 450
#define RETRY_AFTER_FAILURE_MS 5000
#define RELOAD_CHECK_MS 500
#define PERSISTENT_DELAY_MS 250

enum {
    COND_ALWAYS = 0,
    COND_HAS_ACTIVE_BUFF = 1,
    COND_ROUND_START_STACK_EQ = 2,
    COND_ROUND_START_WITHOUT_BUFF = 3,
    COND_ROUND_END_TRANSITION = 4,
    COND_SKILL_USE = 5
};

typedef struct SceneRule {
    char id[64];
    int priority;
    int personality;
    int condition;
    char keyword[64];
    int keyword_value;
    int has_keyword;
    char from_keyword[64];
    int from_value;
    int has_from_keyword;
    int stack;
    unsigned long long skill_id;
    char target_map[96];
    float map_size;
    int preserve_camera;
    int skill_persistent;
    int skill_coin_only;
    int coin_index;
} SceneRule;

typedef struct SeenUnit {
    void *unit;
    uint32_t from_mask;
} SeenUnit;

/* Standard IL2CPP inspection/runtime API. */
typedef void *(*fn_domain_get)(void);
typedef void **(*fn_get_assemblies)(void *, size_t *);
typedef void *(*fn_thread_attach)(void *);
typedef void *(*fn_assembly_image)(void *);
typedef void *(*fn_class_from_name)(void *, const char *, const char *);
typedef void *(*fn_class_parent)(void *);
typedef void *(*fn_class_field)(void *, const char *);
typedef size_t (*fn_field_offset)(void *);
typedef void (*fn_field_static_get)(void *, void *);
typedef void *(*fn_get_methods)(void *, void **);
typedef const char *(*fn_method_name)(void *);
typedef uint32_t (*fn_method_argc)(void *);
typedef uint32_t (*fn_method_flags)(void *, uint32_t *);
typedef void *(*fn_method_param)(void *, uint32_t);
typedef char *(*fn_type_name)(void *);
typedef void *(*fn_runtime_invoke)(void *, void *, void **, void **);
typedef void *(*fn_string_new)(const char *);
typedef void *(*fn_object_unbox)(void *);
typedef void *(*fn_object_get_class)(void *);
/* il2cpp_class_is_assignable_from is C++ bool: the return value is one byte in AL.
   An int-typed declaration picks up garbage upper bits and treats every unit as an ally. */
typedef unsigned char (*fn_assignable)(void *, void *);
typedef void *(*fn_object_get_virtual_method)(void *, void *);
typedef void *(*fn_class_get_type)(void *);
typedef void *(*fn_type_get_object)(void *);
typedef void *(*fn_object_new)(void *);

static fn_domain_get p_domain_get;
static fn_get_assemblies p_get_assemblies;
static fn_thread_attach p_thread_attach;
static fn_assembly_image p_assembly_image;
static fn_class_from_name p_class_from_name;
static fn_class_parent p_class_parent;
static fn_class_field p_class_field;
static fn_field_offset p_field_offset;
static fn_field_static_get p_field_static_get;
static fn_get_methods p_get_methods;
static fn_method_name p_method_name;
static fn_method_argc p_method_argc;
static fn_method_flags p_method_flags;
static fn_method_param p_method_get_param;
static fn_type_name p_type_get_name;
static fn_runtime_invoke p_runtime_invoke;
static fn_string_new p_string_new;
static fn_object_unbox p_object_unbox;
static fn_object_get_class p_object_get_class;
static fn_assignable p_assignable;
static fn_object_get_virtual_method p_object_get_virtual_method;
static fn_class_get_type p_class_get_type;
static fn_type_get_object p_type_get_object;
static fn_object_new p_object_new;

/* Runtime state. */
static SceneRule g_rules[MAX_RULES];
static int g_rule_count;
static int g_enabled = 1;
static int g_log_skills = 1;
static DWORD g_poll_ms = DEFAULT_POLL_MS;
static DWORD g_release_hold_ms = DEFAULT_RELEASE_HOLD_MS;
static DWORD g_fade_out_ms = DEFAULT_FADE_OUT_MS;
static DWORD g_fade_in_ms = DEFAULT_FADE_IN_MS;

static HMODULE g_self;
static HMODULE g_game;
static HANDLE g_log = INVALID_HANDLE_VALUE;
static CRITICAL_SECTION g_log_lock;
static int g_log_lock_ready;
static wchar_t g_runtime_path[2048];
static wchar_t g_shutdown_request_path[2048];
static wchar_t g_shutdown_ready_path[2048];
static wchar_t g_map_query_request_path[2048];
static wchar_t g_map_query_result_path[2048];
static wchar_t g_custom_bg_dir[2048];
static FILETIME g_runtime_ftime;
static DWORD g_runtime_size;

static void *g_kStage, *g_kMap, *g_kMapPreset, *g_kBom, *g_kBattleUnit, *g_kUnit, *g_kAlly, *g_kBuff, *g_kKeyword;
static void *g_kSkillViewer, *g_kActionModel;
static void *g_fStageInstance, *g_fBomInstance;
static void *g_miLateUpdate, *g_miOnEndRound;
static void *g_miStartSkill, *g_miEndSkill, *g_miEndViewer, *g_miGetSkillID;
static void *g_miIsLastCoin;
static void *g_miGetModels, *g_miHasBuff, *g_miGetStack, *g_miChangeMap;
static void *g_miCheckMap, *g_miPreloadMap, *g_miTryJsonSize, *g_miIsMapTransitioning, *g_miGetCurrentMapPreset, *g_miGetSpriteRenderers, *g_miFinishMapTransition;
static void *g_miOriginId, *g_miListCount, *g_miListItem, *g_miGetCurrentRound;

static size_t g_offStageModel, g_offWaveCount, g_offPhase, g_offBuffDetail;
static size_t g_offOriginID, g_offMapSize, g_offCurrentMapName;
static size_t g_offSkillId, g_offViewerAction, g_offActionModel;
static int g_hasOriginField, g_hasSkillIdField;

static void (*g_orig_late_update)(void *, const void *);
static void *g_miGlobalFixedUpdate;
static void (*g_orig_global_fixed_update)(void *, const void *);
static void (*g_orig_on_end_round)(void *, const void *);
static void (*g_orig_start_skill)(void *, void *, int, const void *);
static void (*g_orig_end_skill)(void *, const void *);
static void (*g_orig_end_viewer)(void *, const void *);

static volatile LONG g_busy;
static volatile LONG g_ready;
static DWORD g_last_tick;
static DWORD g_persistent_delay_until;
static int g_persistent_delay_done;
static DWORD g_last_late_update_tick;
static DWORD g_last_reload_check;
static void *g_last_stage_model;
static int g_battle_ready;
static int g_in_command;
static int g_last_round;
static int g_have_round;
static int g_ready_logged;
static int g_round_match[MAX_RULES];
static int g_transition_match[MAX_RULES];
static int g_skill_match[MAX_RULES];
static void *g_skill_viewer;
static int g_skill_coin_index;
static int g_active_rule = -1;
static DWORD g_inactive_since;
static DWORD g_retry_after;
static char g_base_map[96];
static float g_base_size;
static int g_base_valid;
static SeenUnit g_seen[MAX_SEEN_UNITS];
static int g_seen_count;
static void *g_eval_list;

/* Local custom background renderer (official client, local only). */
#define MAX_CUSTOM_LAYERS 48
typedef struct CustomLayerDef {
    char section[16];
    char raw_file[128];
    int width, height;
    float pos[3];
    float rot[3];
    float scale[3];
} CustomLayerDef;
typedef struct Vec3 { float x, y, z; } Vec3;
typedef struct Vec2 { float x, y; } Vec2;
typedef struct RectF { float x, y, width, height; } RectF;
typedef struct ColorF { float r, g, b, a; } ColorF;
static void *g_kUGo, *g_kUTransform, *g_kUSpriteRenderer, *g_kUSprite, *g_kUTexture2D, *g_kUObject, *g_kUComponent;
static void *g_miUCompGetGameObject;
static void *g_hidden_map_go;
#define MAX_HIDDEN_MAP_RENDERERS 512
static void *g_hidden_map_renderers[MAX_HIDDEN_MAP_RENDERERS];
static int g_hidden_map_enabled[MAX_HIDDEN_MAP_RENDERERS];
static int g_hidden_map_count;
static int g_hidden_map_by_go;
static void *g_miUGoCtor, *g_miUGoGetTransform, *g_miUGoAddComponent, *g_miUGoSetActive;
static void *g_miUTransformSetPos, *g_miUTransformSetEuler, *g_miUTransformSetScale;
static void *g_miUSpriteCreate, *g_miUTexCtor2, *g_miUTexCtor4, *g_miUTexLoadRaw, *g_miUTexApply, *g_miUSpriteRendererSetSprite, *g_miUSpriteRendererSetColor, *g_miUSpriteRendererGetColor;
static void *g_kURenderer, *g_miURendererGetEnabled, *g_miURendererSetEnabled, *g_miUCompGetComponentsInChildren;
static void *g_miUObjectDestroy;
static int g_custom_ready;
static void *g_custom_objects[MAX_CUSTOM_LAYERS];
static void *g_custom_renderers[MAX_CUSTOM_LAYERS];
static void *g_xfade_old_objects[MAX_CUSTOM_LAYERS];
static void *g_xfade_old_renderers[MAX_CUSTOM_LAYERS];
static int g_xfade_old_count;
static int g_custom_object_count;

/* GlobalGameManager is used only for its FixedUpdate hook (menu shutdown handling). */
static void *g_kGlobalGameManager;
static int g_fade_pending;       /* 0 none, 1 acquire rule, 2 release rule */
static int g_fade_pending_rule;
static DWORD g_fade_switch_at;
static DWORD g_fade_resume_at;
static int g_xfade_requested;     /* next pending switch should be alpha crossfade */
static int g_xfade_mode;          /* 1 = new custom fades in, 2 = old custom fades out */
static DWORD g_xfade_duration;       /* total scheduling window = max(out, in) */
static DWORD g_xfade_out_duration;   /* outgoing layer alpha 1 -> 0 time */
static DWORD g_xfade_in_duration;    /* incoming layer alpha 0 -> 1 time */
static DWORD g_xfade_start;
static DWORD g_xfade_end;
static int g_xfade_active;
static void *g_xfade_manager;
#define MAX_XFADE_MAP_RENDERERS 256
static void *g_xfade_map_old_renderers[MAX_XFADE_MAP_RENDERERS];
static void *g_xfade_map_new_renderers[MAX_XFADE_MAP_RENDERERS];
static int g_xfade_map_old_count;
static int g_xfade_map_new_count;
static void *g_xfade_map_old_go;
static void *g_xfade_map_old_preset;
static int g_xfade_log_bucket = -1;
static int g_hide_original_retry;
static int g_xfade_settle_to_base;

static void log_line(const char *fmt, ...) __attribute__((format(printf, 1, 2)));
static int get_preset_renderers(void *preset, void **out, int capacity);
static int get_sprite_color(void *renderer, ColorF *out);
static void log_line(const char *fmt, ...) {
    char buf[4096];
    va_list ap;
    DWORD wrote = 0;
    if (g_log == INVALID_HANDLE_VALUE) return;
    va_start(ap, fmt);
    int n = vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    if (g_log_lock_ready) EnterCriticalSection(&g_log_lock);
    WriteFile(g_log, buf, (DWORD)(n < (int)sizeof(buf) ? n : (int)sizeof(buf)), &wrote, NULL);
    if (g_log_lock_ready) LeaveCriticalSection(&g_log_lock);
}

static const char *condition_name(int c) {
    switch (c) {
        case COND_ALWAYS: return "always";
        case COND_HAS_ACTIVE_BUFF: return "has_active_buff";
        case COND_ROUND_START_STACK_EQ: return "round_start_buff_stack_equals";
        case COND_ROUND_START_WITHOUT_BUFF: return "round_start_without_buff";
        case COND_ROUND_END_TRANSITION: return "round_end_buff_transition";
        case COND_SKILL_USE: return "skill_use";
        default: return "?";
    }
}

static int condition_from_name(const char *name) {
    if (!strcmp(name, "always")) return COND_ALWAYS;
    if (!strcmp(name, "has_active_buff")) return COND_HAS_ACTIVE_BUFF;
    if (!strcmp(name, "round_start_buff_stack_equals")) return COND_ROUND_START_STACK_EQ;
    if (!strcmp(name, "round_start_without_buff")) return COND_ROUND_START_WITHOUT_BUFF;
    if (!strcmp(name, "round_end_buff_transition")) return COND_ROUND_END_TRANSITION;
    if (!strcmp(name, "skill_use")) return COND_SKILL_USE;
    return -1;
}

static void *field_of(void *klass, const char *name) {
    return klass ? p_class_field(klass, name) : NULL;
}

static size_t offset_of_field(void *klass, const char *name, int *found) {
    void *f = field_of(klass, name);
    if (!f) { if (found) *found = 0; return 0; }
    if (found) *found = 1;
    return p_field_offset(f);
}

static void *find_method(void *klass, const char *name, unsigned argc) {
    void *it = NULL, *m;
    if (!klass) return NULL;
    while ((m = p_get_methods(klass, &it))) {
        if (strcmp(p_method_name(m), name) != 0) continue;
        if (p_method_argc(m) != argc) continue;
        return m;
    }
    return NULL;
}

static void *find_method_first_param(void *klass, const char *name, unsigned argc, const char *first_type)
{
    void *it = NULL, *m;
    if (!klass || !p_method_get_param || !p_type_get_name) return NULL;
    while ((m = p_get_methods(klass, &it))) {
        if (strcmp(p_method_name(m), name) != 0) continue;
        if (p_method_argc(m) != argc) continue;
        void *param = p_method_get_param(m, 0);
        char *type = param ? p_type_get_name(param) : NULL;
        if (type && strcmp(type, first_type) == 0) return m;
    }
    return NULL;
}

/* Texture2D(int,int) creates mipmaps on Unity 6; LoadRawTextureData then expects
   the full mip chain and rejects our single RGBA32 image. Select the 4-arg
   TextureFormat overload explicitly with mipChain=false instead. */
static void *find_texture2d_ctor4(void) {
    void *it = NULL, *m;
    if (!g_kUTexture2D || !p_method_get_param || !p_type_get_name) return NULL;
    while ((m = p_get_methods(g_kUTexture2D, &it))) {
        if (strcmp(p_method_name(m), ".ctor") != 0 || p_method_argc(m) != 4) continue;
        void *param = p_method_get_param(m, 2);
        char *type = param ? p_type_get_name(param) : NULL;
        if (type && strcmp(type, "UnityEngine.TextureFormat") == 0) return m;
    }
    return NULL;
}

/* GetActivatedBuffStack has two argc-2 overloads.  Pick the one whose second
   parameter is System.Boolean (keyword, isMainKeywordOnly). */
static void *find_stack_method(void *klass) {
    void *it = NULL, *m;
    if (!klass || !p_method_get_param || !p_type_get_name) return NULL;
    while ((m = p_get_methods(klass, &it))) {
        if (strcmp(p_method_name(m), "GetActivatedBuffStack") != 0) continue;
        if (p_method_argc(m) != 2) continue;
        void *param = p_method_get_param(m, 1);
        char *type = param ? p_type_get_name(param) : NULL;
        if (type && strcmp(type, "System.Boolean") == 0) return m;
    }
    return NULL;
}

static void *read_static_object(void *field) {
    void *value = NULL;
    if (field) p_field_static_get(field, &value);
    return value;
}

static void *read_object_field(void *obj, size_t off) {
    return obj ? *(void **)((char *)obj + off) : NULL;
}

static int unbox_bool(void *boxed) {
    if (!boxed) return 0;
    unsigned char *p = (unsigned char *)p_object_unbox(boxed);
    return p ? (int)*p : 0;
}

static int unbox_int(void *boxed) {
    if (!boxed) return 0;
    int *p = (int *)p_object_unbox(boxed);
    return p ? *p : 0;
}

static void log_managed_exception(const char *what, void *exception);

static int invoke_bool(void *method, void *obj, void **args, int *value, const char *what) {
    void *exc = NULL;
    if (!method) return 0;
    void *ret = p_runtime_invoke(method, obj, args, &exc);
    if (exc) { log_managed_exception(what, exc); return 0; }
    if (!ret) { log_line("%s: null result\n", what); return 0; }
    if (value) *value = unbox_bool(ret);
    return 1;
}

static int invoke_ref(void *method, void *obj, void **args, void **out, const char *what) {
    void *exc = NULL;
    if (!method) return 0;
    void *ret = p_runtime_invoke(method, obj, args, &exc);
    if (exc) { log_managed_exception(what, exc); return 0; }
    if (out) *out = ret;
    return 1;
}

static int invoke_int(void *method, void *obj, void **args, int *value, const char *what) {
    void *exc = NULL;
    if (!method) return 0;
    void *ret = p_runtime_invoke(method, obj, args, &exc);
    if (exc) { log_managed_exception(what, exc); return 0; }
    if (!ret) { log_line("%s: null result\n", what); return 0; }
    if (value) *value = unbox_int(ret);
    return 1;
}

static void read_il2cpp_string(void *str, char *out, int cap) {
    out[0] = 0;
    if (!str || (uintptr_t)str < 0x10000 || cap <= 0) return;
    int len = *(int *)((char *)str + 0x10);
    if (len < 0 || len > 1024) { snprintf(out, cap, "<len=%d>", len); return; }
    int n = WideCharToMultiByte(CP_UTF8, 0, (wchar_t *)((char *)str + 0x14),
                                len, out, cap - 1, NULL, NULL);
    if (n < 0) n = 0;
    out[n] = 0;
}

static void log_managed_exception(const char *what, void *exc) {
    log_line("%s: managed exception %p\n", what, exc);
    if (!exc) return;
    void *cls = p_object_get_class ? p_object_get_class(exc) : NULL;
    if (cls && p_class_get_type && p_type_get_name) {
        void *type = p_class_get_type(cls);
        char *type_name = type ? p_type_get_name(type) : NULL;
        if (type_name) log_line("%s: exception_type=%s\n", what, type_name);
    }
    if (!cls || !p_get_methods || !p_method_name || !p_method_argc) return;
    void *method = NULL, *cur = cls;
    for (int depth = 0; cur && !method && depth < 16; depth++) {
        void *it = NULL, *m;
        while ((m = p_get_methods(cur, &it))) {
            const char *name = p_method_name(m);
            if (name && p_method_argc(m) == 0 && strcmp(name, "get_Message") == 0) { method = m; break; }
        }
        if (!method && p_class_parent) cur = p_class_parent(cur);
        else break;
    }
    if (method) {
        void *exc2 = NULL;
        void *ret = p_runtime_invoke(method, exc, NULL, &exc2);
        if (!exc2 && ret) {
            char message[1024];
            read_il2cpp_string(ret, message, sizeof(message));
            log_line("%s: exception_message=%s\n", what, message);
        } else {
            log_line("%s: get_Message failed (exc=%p)\n", what, exc2);
        }
    }
}

static char *trim_in_place(char *s) {
    while (*s == ' ' || *s == '\t') s++;
    size_t n = strlen(s);
    while (n && (s[n - 1] == ' ' || s[n - 1] == '\t' || s[n - 1] == '\r' || s[n - 1] == '\n')) s[--n] = 0;
    return s;
}

static int split_fields(char *line, char *fields[], int max_fields, char sep) {
    int n = 0;
    char *p = line;
    for (;;) {
        if (n >= max_fields) return -1;
        fields[n++] = p;
        char *bar = strchr(p, sep);
        if (!bar) break;
        *bar = 0;
        p = bar + 1;
    }
    return n;
}

static int parse_long_strict(const char *s, long *out) {
    if (!s || !*s) return 0;
    char *end = NULL;
    long v = strtol(s, &end, 10);
    if (!end || *end) return 0;
    *out = v;
    return 1;
}

static int parse_ull_strict(const char *s, unsigned long long *out) {
    if (!s || !*s) return 0;
    char *end = NULL;
    unsigned long long v = strtoull(s, &end, 10);
    if (!end || *end) return 0;
    *out = v;
    return 1;
}

static int parse_float_strict(const char *s, float *out) {
    if (!s || !*s) return 0;
    char *end = NULL;
    double v = strtod(s, &end);
    if (!end || *end) return 0;
    *out = (float)v;
    return 1;
}

static int keyword_value(const char *name, int *value, const char *what, int line_no) {
    void *kw = field_of(g_kKeyword, name);
    if (!kw) {
        log_line("rules line %d: unknown BUFF_UNIQUE_KEYWORD '%s' for %s, rule skipped\n",
                 line_no, name, what);
        return 0;
    }
    int v = 0;
    p_field_static_get(kw, &v);
    *value = v;
    return 1;
}

/* Runtime file is generated by the C# host after JSON validation. It is tab
   separated on purpose: the native side has no general JSON parser. */
static int load_runtime_rules(void) {
    static char text[131072];
    HANDLE f = CreateFileW(g_runtime_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                           NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) {
        log_line("runtime rules missing (%lu); keeping previous configuration\n", GetLastError());
        return 0;
    }
    DWORD got = 0;
    ReadFile(f, text, sizeof(text) - 1, &got, NULL);
    CloseHandle(f);
    text[got] = 0;

    SceneRule tmp[MAX_RULES];
    int tmp_count = 0;
    int new_enabled = 1, new_log_skills = 1, saw_version = 0;
    DWORD new_poll = DEFAULT_POLL_MS, new_hold = DEFAULT_RELEASE_HOLD_MS;
    DWORD new_fade_out = g_fade_out_ms, new_fade_in = g_fade_in_ms;
    char *p = text;
    if ((unsigned char)p[0] == 0xEF && (unsigned char)p[1] == 0xBB && (unsigned char)p[2] == 0xBF) p += 3;
    int line_no = 0;
    while (*p) {
        char *line = p;
        char *nl = strchr(p, '\n');
        if (nl) { *nl = 0; p = nl + 1; } else { p += strlen(p); }
        line_no++;
        line = trim_in_place(line);
        if (!*line || *line == '#') continue;
        if (!strncmp(line, "version=", 8)) {
            long v = 0;
            if (!parse_long_strict(line + 8, &v) || v != 2) {
                log_line("runtime rules: unsupported version line\n");
                return 0;
            }
            saw_version = 1;
        } else if (!strncmp(line, "enabled=", 8)) {
            new_enabled = atoi(line + 8) != 0;
        } else if (!strncmp(line, "poll_ms=", 8)) {
            long v = strtol(line + 8, NULL, 10);
            if (v < 0) v = 0;
            if (v > 5000) v = 5000;
            new_poll = (DWORD)v;
        } else if (!strncmp(line, "release_hold_ms=", 16)) {
            long v = strtol(line + 16, NULL, 10);
            if (v < 0) v = 0;
            if (v > 10000) v = 10000;
            new_hold = (DWORD)v;
        } else if (!strncmp(line, "fade_out_ms=", 12)) {
            long v = strtol(line + 12, NULL, 10);
            if (v < 0) v = 0;
            if (v > 5000) v = 5000;
            new_fade_out = (DWORD)v;
        } else if (!strncmp(line, "fade_in_ms=", 11)) {
            long v = strtol(line + 11, NULL, 10);
            if (v < 0) v = 0;
            if (v > 5000) v = 5000;
            new_fade_in = (DWORD)v;
        } else if (!strncmp(line, "log_skills=", 11)) {
            new_log_skills = atoi(line + 11) != 0;
        } else if (!strncmp(line, "rule\t", 5)) {
            char *fields[16];
            int nf = split_fields(line, fields, 16, '\t');
            if (nf != 12 && nf != 13 && nf != 14) {
                log_line("rules line %d: expected 12/13/14 tab fields, got %d; skipped\n", line_no, nf);
                continue;
            }
            if (tmp_count >= MAX_RULES) {
                log_line("rules line %d: MAX_RULES reached; skipped\n", line_no);
                continue;
            }
            SceneRule r;
            memset(&r, 0, sizeof(r));
            long priority = 0, personality = 0, stack = 0, preserve = 0;
            unsigned long long skill_id = 0;
            float map_size = 0.0f;
            if (!parse_long_strict(fields[2], &priority) || !parse_long_strict(fields[3], &personality) ||
                !parse_long_strict(fields[7], &stack) || !parse_ull_strict(fields[8], &skill_id) ||
                !parse_float_strict(fields[10], &map_size) || !parse_long_strict(fields[11], &preserve)) {
                log_line("rules line %d: numeric value invalid; skipped\n", line_no);
                continue;
            }
            if (strlen(fields[1]) < 1 || strlen(fields[1]) >= sizeof(r.id) ||
                strlen(fields[9]) < 1 || strlen(fields[9]) >= sizeof(r.target_map)) {
                log_line("rules line %d: id/map string length invalid; skipped\n", line_no);
                continue;
            }
            strcpy(r.id, fields[1]);
            r.priority = (int)priority;
            r.personality = (int)personality;
            r.condition = condition_from_name(fields[4]);
            if (r.condition < 0) {
                log_line("rules line %d: unknown condition '%s'; skipped\n", line_no, fields[4]);
                continue;
            }
            strcpy(r.target_map, fields[9]);
            r.map_size = map_size;
            r.preserve_camera = preserve != 0;
            r.stack = (int)stack;
            r.skill_id = skill_id;
            r.coin_index = -1;

            int need_kw = r.condition == COND_HAS_ACTIVE_BUFF || r.condition == COND_ROUND_START_STACK_EQ ||
                          r.condition == COND_ROUND_START_WITHOUT_BUFF || r.condition == COND_ROUND_END_TRANSITION;
            if (need_kw) {
                if (!fields[5][0] || strlen(fields[5]) >= sizeof(r.keyword)) {
                    log_line("rules line %d: keyword required/invalid for %s; skipped\n", line_no, condition_name(r.condition));
                    continue;
                }
                strcpy(r.keyword, fields[5]);
                if (!keyword_value(r.keyword, &r.keyword_value, "keyword", line_no)) continue;
                r.has_keyword = 1;
            }
            if (r.condition == COND_ROUND_END_TRANSITION) {
                if (!fields[6][0] || strlen(fields[6]) >= sizeof(r.from_keyword)) {
                    log_line("rules line %d: from_keyword required/invalid; skipped\n", line_no);
                    continue;
                }
                strcpy(r.from_keyword, fields[6]);
                if (!keyword_value(r.from_keyword, &r.from_value, "from_keyword", line_no)) continue;
                r.has_from_keyword = 1;
            }
            if (r.condition == COND_SKILL_USE && r.skill_id == 0) {
                log_line("rules line %d: skill_id must be non-zero; skipped\n", line_no);
                continue;
            }
            if (r.condition == COND_SKILL_USE && nf >= 13 && fields[12][0]) {
                if (!strcmp(fields[12], "battle")) r.skill_persistent = 1;
                else if (!strcmp(fields[12], "coin_only")) r.skill_coin_only = 1;
                else if (strcmp(fields[12], "skill_only") != 0) {
                    log_line("rules line %d: unknown skill mode '%s'; skipped\n", line_no, fields[12]);
                    continue;
                }
            }
            if (nf == 14 && fields[13][0] && strcmp(fields[13], "-1") != 0) {
                long coin = -1;
                if (!parse_long_strict(fields[13], &coin) || coin < 0 || coin > 31) {
                    log_line("rules line %d: coin_index must be -1 or 0..31; skipped\n", line_no);
                    continue;
                }
                r.coin_index = (int)coin;
            }
            if (r.skill_coin_only && (r.condition != COND_SKILL_USE || r.coin_index < 0)) {
                log_line("rules line %d: mode=coin_only requires condition=skill_use and coin_index>=0; skipped\n", line_no);
                continue;
            }
            log_line("规则[%d] 已载入 | id=%s priority=%d personality=%d condition=%s keyword=%s from=%s stack=%d skill_id=%llu mode=%s coin_index=%d target_map=%s map_size=%.3f preserve=%d\n",
                     tmp_count, r.id, r.priority, r.personality, condition_name(r.condition),
                     r.has_keyword ? r.keyword : "-", r.has_from_keyword ? r.from_keyword : "-",
                     r.stack, r.skill_id, r.skill_persistent ? "battle" : (r.skill_coin_only ? "coin_only" : "skill_only"),
                     r.coin_index, r.target_map, r.map_size, r.preserve_camera);
            tmp[tmp_count++] = r;
        } else {
            log_line("rules line %d: ignored unknown directive\n", line_no);
        }
    }
    if (!saw_version) {
        log_line("runtime rules: missing version line; keeping previous configuration\n");
        return 0;
    }
    memcpy(g_rules, tmp, sizeof(SceneRule) * (size_t)tmp_count);
    g_rule_count = tmp_count;
    g_enabled = new_enabled;
    g_log_skills = new_log_skills;
    g_poll_ms = new_poll;
    g_release_hold_ms = new_hold;
    g_fade_out_ms = new_fade_out;
    g_fade_in_ms = new_fade_in;
    log_line("runtime loaded：运行时配置已生效 | enabled=%d poll_ms=%lu release_hold_ms=%lu log_skills=%d rules=%d\n",
             g_enabled, g_poll_ms, g_release_hold_ms, g_log_skills, g_rule_count);
    log_line("fade config：切换淡入淡出 | fade_out_ms=%lu fade_in_ms=%lu\n", g_fade_out_ms, g_fade_in_ms);
    return 1;
}

static int runtime_file_changed(void) {
    WIN32_FILE_ATTRIBUTE_DATA fad;
    if (!GetFileAttributesExW(g_runtime_path, GetFileExInfoStandard, &fad)) return 0;
    if (CompareFileTime(&fad.ftLastWriteTime, &g_runtime_ftime) != 0 ||
        fad.nFileSizeLow != g_runtime_size) {
        g_runtime_ftime = fad.ftLastWriteTime;
        g_runtime_size = fad.nFileSizeLow;
        return 1;
    }
    return 0;
}

/* ---- game-object helpers -------------------------------------------------- */

static void *get_models_list(void) {
    void *bom = read_static_object(g_fBomInstance);
    if (!bom) return NULL;
    void *list = NULL;
    if (!invoke_ref(g_miGetModels, bom, NULL, &list, "BattleObjectManager.GetModelList")) return NULL;
    return list;
}

static int model_count(void *list) {
    if (!list) return 0;
    if (!g_miListCount || !g_miListItem) {
        void *list_class = p_object_get_class(list);
        g_miListCount = find_method(list_class, "get_Count", 0);
        g_miListItem = find_method(list_class, "get_Item", 1);
    }
    if (!g_miListCount || !g_miListItem) return 0;
    int n = 0;
    if (!invoke_int(g_miListCount, list, NULL, &n, "model list Count")) return 0;
    if (n < 0 || n > 512) return 0;
    return n;
}

static void *model_at(void *list, int i) {
    if (!list || i < 0) return NULL;
    int index = i;
    void *args[1] = { &index };
    void *unit = NULL;
    if (!invoke_ref(g_miListItem, list, args, &unit, "model list get_Item")) return NULL;
    return unit;
}

static int is_ally(void *unit) {
    if (!unit) return 0;
    return p_assignable(g_kAlly, p_object_get_class(unit)) != 0;
}

static int get_origin_id(void *unit) {
    if (!unit) return -1;
    if (g_miOriginId) {
        void *target = p_object_get_virtual_method(unit, g_miOriginId);
        if (!target) target = g_miOriginId;
        int value = 0;
        if (invoke_int(target, unit, NULL, &value, "UnitModel.GetOriginUnitID")) return value;
    }
    if (g_hasOriginField) return *(int *)((char *)unit + g_offOriginID);
    return -1;
}

static int unit_has_buff_value(void *unit, int keyword_value) {
    void *detail = read_object_field(unit, g_offBuffDetail);
    if (!detail) return 0;
    int kw = keyword_value;
    unsigned char main_only = 0;
    void *args[2] = { &kw, &main_only };
    int active = 0;
    return invoke_bool(g_miHasBuff, detail, args, &active, "BuffDetail.HasActivatedBuff") && active;
}

static int unit_buff_stack_value(void *unit, int keyword_value) {
    void *detail = read_object_field(unit, g_offBuffDetail);
    if (!detail) return -9999;
    int kw = keyword_value;
    unsigned char main_only = 0;
    void *args[2] = { &kw, &main_only };
    int stack = 0;
    return invoke_int(g_miGetStack, detail, args, &stack, "BuffDetail.GetActivatedBuffStack") ? stack : -9999;
}

static int identity_matches(void *unit, SceneRule *r) {
    return r->personality == 0 || get_origin_id(unit) == r->personality;
}

static int any_qualifying_has_buff(SceneRule *r, int value) {
    int n = model_count(g_eval_list);
    for (int i = 0; i < n; i++) {
        void *unit = model_at(g_eval_list, i);
        if (!is_ally(unit) || !identity_matches(unit, r)) continue;
        if (unit_has_buff_value(unit, value)) return 1;
    }
    return 0;
}

static int any_qualifying_without_buff(SceneRule *r, int value) {
    int n = model_count(g_eval_list);
    for (int i = 0; i < n; i++) {
        void *unit = model_at(g_eval_list, i);
        if (!is_ally(unit) || !identity_matches(unit, r)) continue;
        if (!unit_has_buff_value(unit, value)) return 1;
    }
    return 0;
}

static int any_qualifying_stack_equals(SceneRule *r, int value, int stack) {
    int n = model_count(g_eval_list);
    for (int i = 0; i < n; i++) {
        void *unit = model_at(g_eval_list, i);
        if (!is_ally(unit) || !identity_matches(unit, r)) continue;
        if (unit_buff_stack_value(unit, value) == stack) return 1;
    }
    return 0;
}

/* ---- round state --------------------------------------------------------- */

static void seen_clear(void) { g_seen_count = 0; }

static SeenUnit *seen_for(void *unit) {
    for (int i = 0; i < g_seen_count; i++) {
        if (g_seen[i].unit == unit) return &g_seen[i];
    }
    if (g_seen_count >= MAX_SEEN_UNITS) return NULL;
    SeenUnit *s = &g_seen[g_seen_count++];
    s->unit = unit;
    s->from_mask = 0;
    return s;
}

static void update_seen_from(void) {
    int n = model_count(g_eval_list);
    for (int i = 0; i < n; i++) {
        void *unit = model_at(g_eval_list, i);
        if (!is_ally(unit)) continue;
        for (int r = 0; r < g_rule_count; r++) {
            SceneRule *rule = &g_rules[r];
            if (rule->condition != COND_ROUND_END_TRANSITION || !rule->has_from_keyword) continue;
            if (!identity_matches(unit, rule)) continue;
            if (!unit_has_buff_value(unit, rule->from_value)) continue;
            SeenUnit *s = seen_for(unit);
            if (s) s->from_mask |= (uint32_t)(1u << r);
        }
    }
}

static void evaluate_transitions_now(void) {
    for (int s = 0; s < g_seen_count; s++) {
        uint32_t mask = g_seen[s].from_mask;
        if (!mask) continue;
        for (int r = 0; r < g_rule_count; r++) {
            SceneRule *rule = &g_rules[r];
            if (rule->condition != COND_ROUND_END_TRANSITION || !(mask & (1u << r))) continue;
            if (!unit_has_buff_value(g_seen[s].unit, rule->keyword_value)) continue;
            if (!g_transition_match[r]) {
        log_line("round-end transition matched：回合结束 Buff 转化命中 | rule[%d] id=%s from=%s -> %s\n",
                         r, rule->id, rule->from_keyword, rule->keyword);
            }
            g_transition_match[r] = 1;
        }
    }
}

/* First evaluation of a battle or of a new round. */
static void on_round_start(const char *why) {
    g_eval_list = get_models_list();
    for (int r = 0; r < g_rule_count; r++) {
        SceneRule *rule = &g_rules[r];
        if (rule->condition == COND_ROUND_START_STACK_EQ) {
            g_round_match[r] = any_qualifying_stack_equals(rule, rule->keyword_value, rule->stack);
            if (g_round_match[r]) log_line("round-start condition matched：回合开始 Buff 层数条件命中 | rule[%d] id=%s stack=%d\n", r, rule->id, rule->stack);
        } else if (rule->condition == COND_ROUND_START_WITHOUT_BUFF) {
            g_round_match[r] = any_qualifying_without_buff(rule, rule->keyword_value);
            if (g_round_match[r]) log_line("round-start condition matched：回合开始“没有 Buff”条件命中 | rule[%d] id=%s without=%s\n", r, rule->id, rule->keyword);
        } else if (rule->condition == COND_SKILL_USE) {
            if (!rule->skill_persistent) g_skill_match[r] = 0;
        }
    }
    seen_clear();
    g_skill_viewer = NULL;
    update_seen_from();
    g_eval_list = NULL;
    log_line("%s: round state refreshed\n", why);
}

/* ---- map switching ------------------------------------------------------- */

static int change_map_to(void *manager, const char *map_id, float map_size, int use_json_size,
                         int preserve_camera, const char *why) {
    void *stage = read_static_object(g_fStageInstance);
    if (!stage || !manager || !map_id || !map_id[0]) return 0;
    void *map_string = p_string_new(map_id);
    if (!map_string) { log_line("%s：无法创建地图名字符串 il2cpp_string_new(%s)\n", why, map_id); return 0; }
    int exists = 0;
    void *check_args[1] = { map_string };
    if (!invoke_bool(g_miCheckMap, manager, check_args, &exists, "CheckContainsMap(before)")) return 0;
    if (!exists) {
        float load_size = map_size;
        int load_wave = -1;
        void *load_args[3] = { map_string, &load_size, &load_wave };
        int ok = 0;
        if (!invoke_bool(g_miPreloadMap, manager, load_args, &ok, "PreloadAndAddMap")) return 0;
        log_line("%s：目标地图尚未加载，调用 PreloadAndAddMap(%s)=%d\n", why, map_id, ok);
        if (!ok) return 0;
        if (!invoke_bool(g_miCheckMap, manager, check_args, &exists, "CheckContainsMap(after)")) return 0;
        if (!exists) { log_line("%s：预载后仍未在地图缓存中找到 %s\n", why, map_id); return 0; }
    }
    float size = map_size;
    if (use_json_size && g_miTryJsonSize) {
        float json_size = 0.0f;
        void *json_args[1] = { &json_size };
        int got_json = 0;
        if (invoke_bool(g_miTryJsonSize, manager, json_args, &got_json, "TryGetCurrentWaveJsonMapSize") &&
            got_json && json_size > 0.0f) {
            size = json_size;
        }
    }
    int wave_index = *(int *)((char *)stage + g_offWaveCount) - 1;
    unsigned char only_load = preserve_camera ? 1 : 0;
    void *args[4] = { map_string, &size, &wave_index, &only_load };
    void *exc = NULL;
    p_runtime_invoke(g_miChangeMap, manager, args, &exc);
    if (exc) { log_line("%s：BattleMapManager.ChangeMap 抛出托管异常 %p\n", why, exc); return 0; }
    if (!strcmp(why, "RESTORE"))
        log_line("%s：正在恢复原背景 | map=%s mapSize=%.3f waveIndex=%d isOnlyLoad=%u preserve=%d\n",
                 why, map_id, size, wave_index, only_load, preserve_camera);
    else
        log_line("%s：正在切换目标背景 | map=%s mapSize=%.3f waveIndex=%d isOnlyLoad=%u preserve=%d\n",
                 why, map_id, size, wave_index, only_load, preserve_camera);
    return 1;
}

/* ---- local custom backgrounds ------------------------------------------- */

static int is_custom_map_id(const char *s) {
    if (!s || strncmp(s, "!custom_", 8) != 0) return 0;
    size_t n = strlen(s);
    if (n <= 8 || n > 95) return 0;
    for (const char *p = s + 8; *p; p++) {
        if ((*p >= 'A' && *p <= 'Z') || (*p >= 'a' && *p <= 'z') || (*p >= '0' && *p <= '9') ||
            *p == '_' || *p == '.' || *p == '-') continue;
        return 0;
    }
    return 1;
}

static void *find_class_in_images_ns(void **images, size_t count, const char *ns, const char *name) {
    for (size_t i = 0; i < count; i++) {
        void *k = p_class_from_name(images[i], ns, name);
        if (k) return k;
    }
    return NULL;
}

static void *find_method_any0(void *klass, const char *name) {
    void *it = NULL, *m;
    if (!klass) return NULL;
    while ((m = p_get_methods(klass, &it))) {
        if (strcmp(p_method_name(m), name) == 0) return m;
    }
    return NULL;
}

static char *read_file_alloc_w(const wchar_t *path, DWORD *out_size) {
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return NULL;
    DWORD size = GetFileSize(h, NULL);
    if (size == INVALID_FILE_SIZE || size == 0 || size > 64u * 1024u * 1024u) { CloseHandle(h); return NULL; }
    char *buf = (char *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, (size_t)size + 1);
    if (!buf) { CloseHandle(h); return NULL; }
    DWORD got = 0;
    BOOL ok = ReadFile(h, buf, size, &got, NULL);
    CloseHandle(h);
    if (!ok || got != size) { HeapFree(GetProcessHeap(), 0, buf); return NULL; }
    buf[size] = 0;
    if (out_size) *out_size = size;
    return buf;
}

static int parse_layer_line(char *line, CustomLayerDef *l) {
    char *f[20];
    int n = split_fields(line, f, 20, '\t');
    if (n != 14 || strcmp(f[0], "layer") != 0) return 0;
    if (strlen(f[1]) == 0 || strlen(f[1]) >= sizeof(l->section)) return 0;
    if (strlen(f[2]) == 0 || strlen(f[2]) >= sizeof(l->raw_file)) return 0;
    if (strstr(f[2], "..") || strchr(f[2], '\\') || strchr(f[2], '/') || strchr(f[2], ':')) return 0;
    long w = 0, h = 0;
    if (!parse_long_strict(f[3], &w) || !parse_long_strict(f[4], &h)) return 0;
    if (w <= 0 || h <= 0 || w > 8192 || h > 8192 || (long long)w * h > 16LL * 1024 * 1024) return 0;
    strcpy(l->section, f[1]);
    strcpy(l->raw_file, f[2]);
    l->width = (int)w;
    l->height = (int)h;
    for (int i = 0; i < 3; i++) {
        if (!parse_float_strict(f[5 + i], &l->pos[i]) ||
            !parse_float_strict(f[8 + i], &l->rot[i]) ||
            !parse_float_strict(f[11 + i], &l->scale[i])) return 0;
    }
    return 1;
}

static void hide_custom_background(void) {
    if (g_custom_object_count <= 0) return;
    for (int i = 0; i < g_custom_object_count; i++) {
        void *go = g_custom_objects[i];
        if (!go) continue;
        void *exc = NULL;
        if (g_miUObjectDestroy) {
            void *args[1] = { go };
            p_runtime_invoke(g_miUObjectDestroy, NULL, args, &exc);
        } else if (g_miUGoSetActive) {
            int active = 0;
            void *args[1] = { &active };
            p_runtime_invoke(g_miUGoSetActive, go, args, &exc);
        }
    }
    log_line("custom background hidden：已移除本地自定义背景 | objects=%d\n", g_custom_object_count);
    g_custom_object_count = 0;
}

static int hide_original_map_visual(void *manager) {
    if (g_hidden_map_go) return 1;
    if (!manager || !g_miGetCurrentMapPreset || !g_miUCompGetGameObject || !g_miUCompGetComponentsInChildren ||
        !g_miURendererGetEnabled || !g_miURendererSetEnabled || !g_kURenderer) return 0;
    void *preset = NULL, *go = NULL;
    if (!invoke_ref(g_miGetCurrentMapPreset, manager, NULL, &preset, "BattleMapManager.GetCurrentMapPreset") || !preset) {
        log_line("hide_original_map failed：GetCurrentMapPreset 返回空\n"); return 0;
    }
    if (!invoke_ref(g_miUCompGetGameObject, preset, NULL, &go, "BattleMapPreset.get_gameObject") || !go) {
        log_line("hide_original_map failed：preset.get_gameObject 返回空\n"); return 0;
    }
    void *renderer_type = p_type_get_object(p_class_get_type(g_kURenderer));
    if (!renderer_type) { log_line("hide_original_map failed：Renderer Type 为空\n"); return 0; }
    unsigned char include_inactive = 1;
    void *cc_args[2] = { renderer_type, &include_inactive };
    void *all = NULL;
    if (!invoke_ref(g_miUCompGetComponentsInChildren, preset, cc_args, &all,
                    "BattleMapPreset.GetComponentsInChildren(Renderer, true)") || !all) {
        log_line("hide_original_map failed：GetComponentsInChildren(Renderer) 返回空\n"); return 0;
    }
    uintptr_t length = *(uintptr_t *)((char *)all + 0x18);
    void **items = (void **)((char *)all + 0x20);
    int n = 0;
    for (uintptr_t i = 0; i < length && n < MAX_HIDDEN_MAP_RENDERERS; i++) {
        void *renderer = items[i];
        if (!renderer) continue;
        int enabled = 0;
        if (!invoke_bool(g_miURendererGetEnabled, renderer, NULL, &enabled, "Renderer.get_enabled")) continue;
        g_hidden_map_renderers[n] = renderer;
        g_hidden_map_enabled[n] = enabled ? 1 : 0;
        n++;
        if (enabled) {
            unsigned char no = 0;
            void *en_args[1] = { &no };
            invoke_ref(g_miURendererSetEnabled, renderer, en_args, NULL, "Renderer.set_enabled(false) for original map");
        }
    }
    g_hidden_map_count = n;
    if (n <= 0) {
        unsigned char act = 0; void *a[1] = { &act };
        if (!invoke_ref(g_miUGoSetActive, go, a, NULL, "OriginalMap.GameObject.SetActive(false) (no Renderer)")) return 0;
        g_hidden_map_by_go = 1;
        log_line("custom background：GetComponentsInChildren(Renderer) 为空，回退 GameObject.SetActive(false) 隐藏 | preset=%p\n", preset);
    } else {
        g_hidden_map_by_go = 0;
        log_line("custom background：已隐藏原地图全部 Renderer（含非精灵建筑；保留 GameObject 激活） | count=%d gameObject=%p\n", n, go);
    }
    g_hidden_map_go = go;
    return 1;
}

static void restore_original_map_visual(void) {
    if (!g_hidden_map_go) return;
    if (g_hidden_map_by_go) {
        unsigned char act = 1; void *a[1] = { &act };
        if (invoke_ref(g_miUGoSetActive, g_hidden_map_go, a, NULL, "OriginalMap.GameObject.SetActive(true) fallback"))
            log_line("custom background：已恢复原地图 GameObject 显示（SetActive true）\n");
    } else {
        int changed = 0;
        for (int i = 0; i < g_hidden_map_count; i++) {
            if (!g_hidden_map_enabled[i]) continue;
            unsigned char yes = 1;
            void *args[1] = { &yes };
            if (invoke_ref(g_miURendererSetEnabled, g_hidden_map_renderers[i], args, NULL,
                           "Renderer.set_enabled(true) restore original map")) changed++;
        }
        log_line("custom background：已恢复原地图全部 Renderer 启用 | restored=%d / %d\n", changed, g_hidden_map_count);
    }
    g_hidden_map_count = 0;
    g_hidden_map_by_go = 0;
    g_hidden_map_go = NULL;
}

static void init_custom_background_support(void **images, size_t count) {
    g_kUGo = find_class_in_images_ns(images, count, "UnityEngine", "GameObject");
    g_kUTransform = find_class_in_images_ns(images, count, "UnityEngine", "Transform");
    g_kUSpriteRenderer = find_class_in_images_ns(images, count, "UnityEngine", "SpriteRenderer");
    g_kUSprite = find_class_in_images_ns(images, count, "UnityEngine", "Sprite");
    g_kUTexture2D = find_class_in_images_ns(images, count, "UnityEngine", "Texture2D");
    g_kUObject = find_class_in_images_ns(images, count, "UnityEngine", "Object");
    g_kUComponent = find_class_in_images_ns(images, count, "UnityEngine", "Component");
    g_kURenderer = find_class_in_images_ns(images, count, "UnityEngine", "Renderer");
    if (!p_class_get_type || !p_type_get_object || !p_object_new ||
        !g_kUGo || !g_kUTransform || !g_kUSpriteRenderer || !g_kUSprite || !g_kUTexture2D || !g_kUObject) {
        log_line("custom background：Unity 类/API 不可用，自定义背景功能停用\n");
        return;
    }
    g_miUGoCtor = find_method(g_kUGo, ".ctor", 1);
    g_miUGoGetTransform = find_method(g_kUGo, "get_transform", 0);
    g_miUGoAddComponent = find_method(g_kUGo, "AddComponent", 1);
    g_miUGoSetActive = find_method(g_kUGo, "set_active", 1);
    g_miUTransformSetPos = find_method(g_kUTransform, "set_position", 1);
    g_miUTransformSetEuler = find_method(g_kUTransform, "set_eulerAngles", 1);
    g_miUTransformSetScale = find_method(g_kUTransform, "set_localScale", 1);
    g_miUSpriteCreate = find_method_first_param(g_kUSprite, "Create", 4, "UnityEngine.Texture2D");
    g_miUTexCtor2 = find_method(g_kUTexture2D, ".ctor", 2);
    g_miUTexCtor4 = find_texture2d_ctor4();
    g_miUTexLoadRaw = find_method_first_param(g_kUTexture2D, "LoadRawTextureData", 2, "System.IntPtr");
    g_miUTexApply = find_method(g_kUTexture2D, "Apply", 0);
    g_miUSpriteRendererSetSprite = find_method(g_kUSpriteRenderer, "set_sprite", 1);
    g_miUSpriteRendererSetColor = find_method(g_kUSpriteRenderer, "set_color", 1);
    g_miUSpriteRendererGetColor = find_method(g_kUSpriteRenderer, "get_color", 0);
    g_miUObjectDestroy = find_method(g_kUObject, "Destroy", 1);
    g_miUCompGetComponentsInChildren = find_method_first_param(g_kUComponent, "GetComponentsInChildren", 2, "System.Type");
    if (g_kURenderer) {
        g_miURendererGetEnabled = find_method(g_kURenderer, "get_enabled", 0);
        g_miURendererSetEnabled = find_method(g_kURenderer, "set_enabled", 1);
    }
    g_miUCompGetGameObject = find_method(g_kUComponent, "get_gameObject", 0);
    if (!g_miUGoCtor || !g_miUGoGetTransform || !g_miUGoAddComponent || !g_miUTransformSetPos ||
        !g_miUTransformSetEuler || !g_miUTransformSetScale || !g_miUSpriteCreate || !g_miUTexCtor2 ||
        !g_miUTexCtor4 || !g_miUTexLoadRaw || !g_miUTexApply || !g_miUSpriteRendererSetSprite ||
        !g_kUComponent || !g_miUCompGetGameObject || !g_miUGoSetActive || !g_miUSpriteRendererSetColor || !g_miUSpriteRendererGetColor ||
        !g_kURenderer || !g_miURendererGetEnabled || !g_miURendererSetEnabled || !g_miUCompGetComponentsInChildren) {
        log_line("custom background：Unity 精灵 API 查找失败（go=%p tr=%p sr=%p sprite=%p tex=%p）\n",
                 g_miUGoCtor, g_miUTransformSetPos, g_miUSpriteRendererSetSprite, g_miUSpriteCreate, g_miUTexCtor2);
        return;
    }
    g_custom_ready = 1;
    log_line("custom background：本地精灵创建 API 已就绪（本地构建）\n");
}

static int show_custom_background(const char *map_id) {
    if (!g_custom_ready) {
        log_line("custom background load failed：本地精灵 API 未就绪 | map=%s\n", map_id);
        return 0;
    }
    if (!is_custom_map_id(map_id)) return 0;
    wchar_t wname[128];
    if (MultiByteToWideChar(CP_UTF8, 0, map_id, -1, wname, 128) <= 0) return 0;
    wchar_t layout_path[2048];
    swprintf(layout_path, 2048, L"%ls\\%ls\\layout.tsv", g_custom_bg_dir, wname);
    char *text = read_file_alloc_w(layout_path, NULL);
    if (!text) { log_line("custom background load failed：找不到 layout.tsv | map=%s\n", map_id); return 0; }

    CustomLayerDef layers[MAX_CUSTOM_LAYERS];
    int layer_count = 0;
    char *line = text;
    while (*line) {
        char *e = strchr(line, '\n');
        if (e) *e = 0;
        size_t len = strlen(line);
        if (len && line[len - 1] == '\r') line[len - 1] = 0;
        if (strncmp(line, "layer\t", 6) == 0) {
            if (layer_count >= MAX_CUSTOM_LAYERS) {
                log_line("custom background load failed：层数超过 %d | map=%s\n", MAX_CUSTOM_LAYERS, map_id);
                HeapFree(GetProcessHeap(), 0, text);
                return 0;
            }
            if (!parse_layer_line(line, &layers[layer_count])) {
                log_line("custom background load failed：layout.tsv 第 %d 层无效 | map=%s\n", layer_count, map_id);
                HeapFree(GetProcessHeap(), 0, text);
                return 0;
            }
            layer_count++;
        }
        if (!e) break;
        line = e + 1;
    }
    HeapFree(GetProcessHeap(), 0, text);
    if (layer_count <= 0) {
        log_line("custom background load failed：layout.tsv 没有层 | map=%s\n", map_id);
        return 0;
    }

    if (g_custom_object_count > 0) {
        if (g_xfade_requested) {
            for (int i = 0; i < g_custom_object_count; i++) {
                g_xfade_old_objects[i] = g_custom_objects[i];
                g_xfade_old_renderers[i] = g_custom_renderers[i];
            }
            g_xfade_old_count = g_custom_object_count;
            g_custom_object_count = 0;
            log_line("crossfade：保留旧自定义背景作为渐隐层 | old_layers=%d\n", g_xfade_old_count);
        } else {
            hide_custom_background();
        }
    }
    int failed = 0;
    for (int i = 0; i < layer_count && !failed; i++) {
        CustomLayerDef *l = &layers[i];
        wchar_t raw_path[2100];
        swprintf(raw_path, 2100, L"%ls\\%ls\\%hs", g_custom_bg_dir, wname, l->raw_file);
        DWORD raw_size = 0;
        char *raw = read_file_alloc_w(raw_path, &raw_size);
        if (!raw || raw_size != (DWORD)((DWORD)l->width * (DWORD)l->height * 4u)) {
            if (raw) HeapFree(GetProcessHeap(), 0, raw);
            log_line("custom background load failed：第 %d 层 raw 文件缺失或大小不符 | map=%s file=%hs\n",
                     i, map_id, l->raw_file);
            failed = 1;
            break;
        }

        int width = l->width, height = l->height;
        void *tex = p_object_new(g_kUTexture2D);
        int texture_format = 4; /* UnityEngine.TextureFormat.RGBA32 */
        unsigned char mip_chain = 0;
        void *ctor_args[4] = { &width, &height, &texture_format, &mip_chain };
        if (!tex || !invoke_ref(g_miUTexCtor4, tex, ctor_args, NULL, "Texture2D.ctor(width,height,TextureFormat.RGBA32,mipChain=false)")) {
            HeapFree(GetProcessHeap(), 0, raw); failed = 1; break;
        }
        void *raw_ptr = raw;
        int raw_len = (int)raw_size;
        void *load_args[2] = { &raw_ptr, &raw_len };
        if (!invoke_ref(g_miUTexLoadRaw, tex, load_args, NULL, "Texture2D.LoadRawTextureData")) {
            HeapFree(GetProcessHeap(), 0, raw); failed = 1; break;
        }
        if (!invoke_ref(g_miUTexApply, tex, NULL, NULL, "Texture2D.Apply")) {
            HeapFree(GetProcessHeap(), 0, raw); failed = 1; break;
        }
        HeapFree(GetProcessHeap(), 0, raw);

        RectF rc = { 0.0f, 0.0f, (float)l->width, (float)l->height };
        Vec2 pivot = { 0.5f, 0.5f };
        float ppu = 100.0f;
        void *screen_args[4] = { tex, &rc, &pivot, &ppu };
        void *sprite = NULL;
        if (!invoke_ref(g_miUSpriteCreate, NULL, screen_args, &sprite, "Sprite.Create") || !sprite) {
            failed = 1; break;
        }
        void *go = p_object_new(g_kUGo);
        if (!go) { failed = 1; break; }
        /* The generated GameObject keeps the original custom-background name
           from the JSON (for example !custom_religion), not an internal label. */
        void *go_name = p_string_new(map_id);
        void *go_ctor_args[1] = { go_name };
        if (!invoke_ref(g_miUGoCtor, go, go_ctor_args, NULL, "GameObject..ctor")) { failed = 1; break; }
        g_custom_objects[g_custom_object_count++] = go;

        void *type_obj = p_type_get_object(p_class_get_type(g_kUSpriteRenderer));
        void *add_args[1] = { type_obj };
        void *renderer = NULL;
        if (!type_obj || !invoke_ref(g_miUGoAddComponent, go, add_args, &renderer, "GameObject.AddComponent(SpriteRenderer)") || !renderer) {
            failed = 1; break;
        }
        g_custom_renderers[g_custom_object_count - 1] = renderer;
        void *sprite_args[1] = { sprite };
        if (!invoke_ref(g_miUSpriteRendererSetSprite, renderer, sprite_args, NULL, "SpriteRenderer.set_sprite")) { failed = 1; break; }

        void *tf = NULL;
        if (!invoke_ref(g_miUGoGetTransform, go, NULL, &tf, "GameObject.get_transform") || !tf) { failed = 1; break; }
        Vec3 pos = { l->pos[0], l->pos[1], l->pos[2] };
        Vec3 rot = { l->rot[0], l->rot[1], l->rot[2] };
        Vec3 scale = { l->scale[0], l->scale[1], l->scale[2] };
        void *pos_args[1] = { &pos };
        void *rot_args[1] = { &rot };
        void *scale_args[1] = { &scale };
        if (!invoke_ref(g_miUTransformSetPos, tf, pos_args, NULL, "Transform.set_position") ||
            !invoke_ref(g_miUTransformSetEuler, tf, rot_args, NULL, "Transform.set_eulerAngles") ||
            !invoke_ref(g_miUTransformSetScale, tf, scale_args, NULL, "Transform.set_localScale")) { failed = 1; break; }
    }

    if (failed) {
        log_line("custom background load failed：创建精灵层失败 | map=%s\n", map_id);
        hide_custom_background();
        return 0;
    }
    log_line("custom background activated：已在客户端本地显示自定义背景 | map=%s layers=%d\n", map_id, layer_count);
    return 1;
}

/* ---- screen fade around map changes ------------------------------------- */

static DWORD fade_effective_ms(DWORD milliseconds) {
    return milliseconds > 5000 ? 5000 : milliseconds; /* arbitrary 0..5000 ms allowed */
}

static int set_renderer_bank_alpha(void **renderers, int count, float alpha) {
    if (!g_miUSpriteRendererSetColor) return 0;
    for (int i = 0; i < count; i++) {
        if (!renderers[i]) continue;
        ColorF color = { 1.0f, 1.0f, 1.0f, alpha };
        void *args[1] = { &color };
        if (!invoke_ref(g_miUSpriteRendererSetColor, renderers[i], args, NULL,
                        "SpriteRenderer.set_color(alpha crossfade)")) return 0;
    }
    return 1;
}

static int get_sprite_color(void *renderer, ColorF *out) {
    if (!renderer || !out || !g_miUSpriteRendererGetColor) return 0;
    void *ret = NULL;
    if (!invoke_ref(g_miUSpriteRendererGetColor, renderer, NULL, &ret, "SpriteRenderer.get_color") || !ret) return 0;
    ColorF *p = (ColorF *)p_object_unbox(ret);
    if (!p) return 0;
    *out = *p;
    return 1;
}

static int set_custom_alpha(float alpha) {
    return set_renderer_bank_alpha(g_custom_renderers, g_custom_object_count, alpha);
}

static void destroy_custom_bank(void **objects, int count) {
    for (int i = 0; i < count; i++) {
        void *go = objects[i];
        if (!go) continue;
        void *exc = NULL;
        if (g_miUObjectDestroy) {
            void *args[1] = { go };
            p_runtime_invoke(g_miUObjectDestroy, NULL, args, &exc);
        }
        objects[i] = NULL;
    }
}

static int get_preset_renderers(void *preset, void **out, int capacity) {
    if (!preset || !g_miGetSpriteRenderers || !out || capacity <= 0) return 0;
    void *arr = NULL;
    if (!invoke_ref(g_miGetSpriteRenderers, preset, NULL, &arr, "BattleMapPreset.GetSpriteRenderers") || !arr)
        return 0;
    /* Il2CppArray<double/pointer> size on x64: obj(16) + bounds(8) + max_length(8) = 0x20 */
    uintptr_t length = *(uintptr_t *)((char *)arr + 0x18);
    if (length > (uintptr_t)capacity) length = (uintptr_t)capacity;
    void **items = (void **)((char *)arr + 0x20);
    int n = 0;
    for (uintptr_t i = 0; i < length; i++) if (items[i]) out[n++] = items[i];
    return n;
}

/* Crossfade is only needed when exactly one side is a custom background:
   - mode 1 (new custom): old official map stays visible under it; the custom
     sprites go alpha 0->1. At the end the official map is hidden.
   - mode 2 (old custom): the new map is visible under the custom sprites; the
     custom sprites go alpha 1->0. At the end the custom objects are destroyed.
   Official -> official delegates to the game's own ChangeMap transition. */
static void advance_crossfade(DWORD now);

static int fade_begin_out(int type, int rule_index, DWORD now) {
    int old_custom = g_active_rule >= 0 && is_custom_map_id(g_rules[g_active_rule].target_map);
    int new_custom = type == 1 && rule_index >= 0 && is_custom_map_id(g_rules[rule_index].target_map);
    DWORD d_out = fade_effective_ms(g_fade_out_ms);
    DWORD d_in = fade_effective_ms(g_fade_in_ms);
    int mode = new_custom ? 1 : (old_custom ? 2 : 3);
    /* Fade-out controls the outgoing layer and fade-in controls the incoming
       layer.  Start both timelines together, but do not derive one from the
       other (previously they both used max).  official->custom has only an
       incoming custom layer; custom->official has only an outgoing custom
       layer; official->official and custom->custom animate both. */
    DWORD out_duration = (mode == 1 && !old_custom) ? 0 : d_out;
    DWORD in_duration = (mode == 2) ? 0 : d_in;
    DWORD duration = out_duration > in_duration ? out_duration : in_duration;
    if (duration == 0) return 0;
    /* After acquiring a custom background from an official target (not the
       initial base->custom case), restore the manager map/camera to the saved
       base once the custom layer is fully opaque.  The map reset happens
       underneath the fully opaque custom layer, so no base background flashes;
       this also restores the original camera zoom/size that ChangeMap changed. */
    g_xfade_settle_to_base = (mode == 1 && !old_custom) ? 1 : 0;
    if (mode == 3) {
        /* Official -> official. Capture the current map renderers now; after
           ChangeMap we finish the game's own wipe immediately and alpha-fade
           the two presets against each other ourselves. */
        void *old_preset = NULL;
        if (!g_xfade_manager ||
            !invoke_ref(g_miGetCurrentMapPreset, g_xfade_manager, NULL, &old_preset, "GetCurrentMapPreset(old)") || !old_preset)
            return 0;
        g_xfade_map_old_count = get_preset_renderers(old_preset, g_xfade_map_old_renderers, MAX_XFADE_MAP_RENDERERS);
        g_xfade_map_old_preset = old_preset;
        g_xfade_map_old_go = NULL;
        if (!g_xfade_map_old_count ||
            !invoke_ref(g_miUCompGetGameObject, old_preset, NULL, &g_xfade_map_old_go, "old map get_gameObject") ||
            !g_xfade_map_old_go)
            return 0;
        g_xfade_map_new_count = 0;
    }

    g_fade_pending = type;
    g_fade_pending_rule = rule_index;
    g_fade_switch_at = now; /* apply immediately on the next evaluation tick; fade happens after switch */
    g_xfade_requested = 1;
    g_xfade_mode = mode;
    g_xfade_duration = duration;
    g_xfade_out_duration = out_duration;
    g_xfade_in_duration = in_duration;
    log_line("crossfade：准备直接渐变（无黑幕） | type=%d rule=%d mode=%s fade_out_ms=%lu fade_in_ms=%lu total_ms=%lu\n",
             type, rule_index, mode == 1 ? "new-custom-fade-in" : (mode == 2 ? "old-custom-fade-out" : "official-official-alpha"),
             out_duration, in_duration, duration);
    return 1;
}

static void fade_begin_in(DWORD now) {
    (void)now;
    /* The caller's `now` was captured before acquire_rule/show_custom_background or
       ChangeMap.  Those can take tens/hundreds of ms, which previously made the
       fade start in the past and finish in one tick (looked like no fade).
       Start the alpha animation from the actual post-switch time. */
    now = GetTickCount();
    g_fade_resume_at = 0;
    if (!g_xfade_requested) return; /* regular official->official uses the game's own transition */
    int mode = g_xfade_mode;
    DWORD duration = g_xfade_duration;
    DWORD out_duration = g_xfade_out_duration;
    DWORD in_duration = g_xfade_in_duration;
    g_xfade_requested = 0;
    g_xfade_mode = 0;
    g_xfade_duration = 0;
    g_xfade_out_duration = 0;
    g_xfade_in_duration = 0;
    if (duration == 0) return;
    g_xfade_duration = duration; /* advance_crossfade needs the active timers */
    g_xfade_out_duration = out_duration;
    g_xfade_in_duration = in_duration;
    g_xfade_log_bucket = -1;
    if (mode == 3) {
        if (!g_xfade_manager) return;
        invoke_ref(g_miFinishMapTransition, g_xfade_manager, NULL, NULL, "BattleMapManager.FinishMapTransition (official crossfade)");
        void *new_preset = NULL;
        invoke_ref(g_miGetCurrentMapPreset, g_xfade_manager, NULL, &new_preset, "GetCurrentMapPreset(new)");
        g_xfade_map_new_count = get_preset_renderers(new_preset, g_xfade_map_new_renderers, MAX_XFADE_MAP_RENDERERS);
        if (!new_preset || new_preset == g_xfade_map_old_preset || g_xfade_map_new_count <= 0) {
            log_line("crossfade warning：官方地图目标未变化或无法取得渲染器，跳过本次 alpha（恢复新地图 alpha=1）\n");
            if (new_preset) set_renderer_bank_alpha(g_xfade_map_new_renderers, g_xfade_map_new_count, 1.0f);
            return;
        }
        if (g_xfade_map_old_go) { unsigned char active = 1; void *args[1] = { &active };
            invoke_ref(g_miUGoSetActive, g_xfade_map_old_go, args, NULL, "old map SetActive(true) for crossfade"); }
        set_renderer_bank_alpha(g_xfade_map_old_renderers, g_xfade_map_old_count, 1.0f);
        set_renderer_bank_alpha(g_xfade_map_new_renderers, g_xfade_map_new_count, 0.0f);
        float check = -1.0f; ColorF cc;
        if (g_xfade_map_new_count > 0 && get_sprite_color(g_xfade_map_new_renderers[0], &cc)) check = cc.a;
        log_line("crossfade debug：start now=%lu total=%lu fade_out=%lu fade_in=%lu new_colors=%d observed_new_alpha=%.3f\n",
                 now, duration, out_duration, in_duration, g_xfade_map_new_count, check);
        g_xfade_mode = 3;
        g_xfade_active = 1;
        g_xfade_start = now;
        g_xfade_end = now + duration;
        g_fade_resume_at = now + duration;
        log_line("crossfade：官方↔官方 alpha 交叉淡化开始 | old_renderers=%d new_renderers=%d fade_out_ms=%lu fade_in_ms=%lu total_ms=%lu\n",
                 g_xfade_map_old_count, g_xfade_map_new_count, out_duration, in_duration, duration);
        advance_crossfade(now);
        return;
    }
    if (g_custom_object_count <= 0) return;
    if (mode == 1) {
        if (g_active_rule < 0 || !is_custom_map_id(g_rules[g_active_rule].target_map)) return;
        set_custom_alpha(0.0f);
        if (g_xfade_old_count > 0) set_renderer_bank_alpha(g_xfade_old_renderers, g_xfade_old_count, 1.0f);
        g_xfade_mode = 1;
        g_xfade_active = 1;
        g_xfade_start = now;
        g_xfade_end = now + duration;
        g_fade_resume_at = now + duration;
        log_line("crossfade：新背景开始渐显（旧地图保留在下方） | fade_out_ms=%lu fade_in_ms=%lu total_ms=%lu\n",
                 out_duration, in_duration, duration);
        advance_crossfade(now);
    } else {
        /* ChangeMap starts the game's own screen transition (which can briefly
           show the previous official map/its buildings). Finish it immediately
           and reveal the new official map directly under the fading custom. */
        if (g_xfade_manager)
            invoke_ref(g_miFinishMapTransition, g_xfade_manager, NULL, NULL,
                       "BattleMapManager.FinishMapTransition (custom->official)");
        set_custom_alpha(1.0f);
        g_xfade_mode = 2;
        g_xfade_active = 1;
        g_xfade_start = now;
        g_xfade_end = now + duration;
        g_fade_resume_at = now + duration;
        log_line("crossfade：旧自定义背景开始渐隐（新地图已在其下方） | fade_out_ms=%lu fade_in_ms=%lu total_ms=%lu\n",
                 out_duration, in_duration, duration);
        advance_crossfade(now);
    }
}

static float xfade_progress(DWORD elapsed, DWORD duration) {
    if (!duration) return 1.0f;
    float p = (float)elapsed / (float)duration;
    if (p < 0.0f) p = 0.0f;
    if (p > 1.0f) p = 1.0f;
    return p;
}

static void advance_crossfade(DWORD now) {
    if (!g_xfade_active) return;
    DWORD duration = g_xfade_duration; /* total window = max(out, in) */
    DWORD elapsed = now - g_xfade_start;
    float out_p = xfade_progress(elapsed, g_xfade_out_duration);
    float in_p = xfade_progress(elapsed, g_xfade_in_duration);
    float total_p = xfade_progress(elapsed, duration);
    int bucket = (int)(total_p * 4.0f);
    if (g_xfade_mode == 3) {
        set_renderer_bank_alpha(g_xfade_map_old_renderers, g_xfade_map_old_count, 1.0f - out_p);
        set_renderer_bank_alpha(g_xfade_map_new_renderers, g_xfade_map_new_count, in_p);
        if (bucket > g_xfade_log_bucket) { g_xfade_log_bucket = bucket; float c3 = -1.0f; ColorF cc3;
            if (g_xfade_map_new_count > 0 && get_sprite_color(g_xfade_map_new_renderers[0], &cc3)) c3 = cc3.a;
            log_line("crossfade progress：mode=3 elapsed=%lu out_progress=%.3f in_progress=%.3f old_alpha=%.3f new_alpha=%.3f new_renderer_color_alpha=%.3f\n",
                     (unsigned long)elapsed, out_p, in_p, 1.0f - out_p, in_p, c3); }
        if (elapsed >= duration) {
            set_renderer_bank_alpha(g_xfade_map_new_renderers, g_xfade_map_new_count, 1.0f);
            set_renderer_bank_alpha(g_xfade_map_old_renderers, g_xfade_map_old_count, 1.0f); /* do not leave cached old map alpha0 */
            if (g_xfade_map_old_go) { unsigned char active = 0; void *args[1] = { &active };
                invoke_ref(g_miUGoSetActive, g_xfade_map_old_go, args, NULL, "old map SetActive(false) after crossfade"); }
            g_xfade_active = 0; g_xfade_mode = 0; g_xfade_duration = 0;
            g_xfade_out_duration = 0; g_xfade_in_duration = 0;
            g_xfade_map_old_count = 0; g_xfade_map_new_count = 0;
            log_line("crossfade：官方↔官方 alpha 交叉淡化完成，旧 map 已隐藏\n");
        }
        return;
    }
    if (g_xfade_mode == 1 && g_custom_object_count <= 0) {
        g_xfade_active = 0; g_xfade_mode = 0; g_xfade_duration = 0;
        g_xfade_out_duration = 0; g_xfade_in_duration = 0;
        return;
    }
    float alpha = g_xfade_mode == 1 ? in_p : 1.0f - out_p;
    set_custom_alpha(alpha);
    if (g_xfade_old_count > 0) set_renderer_bank_alpha(g_xfade_old_renderers, g_xfade_old_count, 1.0f - out_p);
    if (bucket > g_xfade_log_bucket) { g_xfade_log_bucket = bucket; float c = -1.0f; ColorF cc;
        if (g_custom_object_count > 0 && get_sprite_color(g_custom_renderers[0], &cc)) c = cc.a;
        log_line("crossfade progress：mode=%d elapsed=%lu out_progress=%.3f in_progress=%.3f computed_alpha=%.3f custom_renderer_color_alpha=%.3f\n",
                 g_xfade_mode, (unsigned long)elapsed, out_p, in_p, alpha, c); }
    if (elapsed >= duration) {
        int mode = g_xfade_mode;
        g_xfade_active = 0;
        g_xfade_mode = 0;
        g_xfade_duration = 0;
        g_xfade_out_duration = 0;
        g_xfade_in_duration = 0;
        if (mode == 1) {
            if (g_xfade_old_count > 0) {
                destroy_custom_bank(g_xfade_old_objects, g_xfade_old_count);
                g_xfade_old_count = 0;
            }
            if (g_xfade_settle_to_base) {
                g_xfade_settle_to_base = 0;
                if (g_base_valid && g_xfade_manager) {
                    if (change_map_to(g_xfade_manager, g_base_map, g_base_size, 0, 0, "CUSTOM_SETTLE")) {
                        invoke_ref(g_miFinishMapTransition, g_xfade_manager, NULL, NULL,
                                   "BattleMapManager.FinishMapTransition (custom settle base)");
                        log_line("crossfade settle：自定义已完全显现，底层地图已静默复位为 base（恢复镜头/地图尺寸） | base=%s\n", g_base_map);
                    } else {
                        log_line("crossfade settle warning：自定义已完全显现，但复位 base 地图失败（镜头/地图尺寸可能残留）\n");
                    }
                }
            }
            if (!hide_original_map_visual(g_xfade_manager)) {
                log_line("custom background warning：渐变完成但未能隐藏原地图显示；每帧重试隐藏\n");
                g_hide_original_retry = 1;
            } else g_hide_original_retry = 0;
            log_line("crossfade：新自定义背景已完全显现，原地图隐藏\n");
        } else {
            hide_custom_background();
            log_line("crossfade：旧自定义背景已完全消失\n");
        }
    }
}

static void cancel_fade_state(int restore_screen) {
    (void)restore_screen;
    if (g_xfade_active && g_xfade_mode == 3) {
        set_renderer_bank_alpha(g_xfade_map_new_renderers, g_xfade_map_new_count, 1.0f);
        if (g_xfade_map_old_go) { unsigned char active = 0; void *args[1] = { &active };
            invoke_ref(g_miUGoSetActive, g_xfade_map_old_go, args, NULL, "abort official crossfade hide old map"); }
        g_xfade_map_old_count = 0; g_xfade_map_new_count = 0; g_xfade_map_old_go = NULL; g_xfade_map_old_preset = NULL;
    }
    if (g_xfade_old_count > 0) {
        destroy_custom_bank(g_xfade_old_objects, g_xfade_old_count);
        g_xfade_old_count = 0;
    }
    g_fade_pending = 0;
    g_fade_pending_rule = -1;
    g_fade_switch_at = 0;
    g_fade_resume_at = 0;
    g_xfade_requested = 0;
    g_xfade_mode = 0;
    g_xfade_duration = 0;
    g_xfade_out_duration = 0;
    g_xfade_in_duration = 0;
    g_xfade_active = 0;
    g_xfade_end = 0;
    g_xfade_settle_to_base = 0;
}

static void init_global_manager_support(void **images, size_t count) {
    g_kGlobalGameManager = find_class_in_images_ns(images, count, "", "GlobalGameManager");
    if (g_kGlobalGameManager)
        g_miGlobalFixedUpdate = find_method(g_kGlobalGameManager, "FixedUpdate", 0);
    if (!g_kGlobalGameManager || !g_miGlobalFixedUpdate) {
        log_line("global manager：找不到 GlobalGameManager.FixedUpdate，菜单退出将只能依赖战斗 LateUpdate\n");
        return;
    }
    log_line("global manager：GlobalGameManager.FixedUpdate 已就绪（用于非战斗菜单退出）\n");
}

static void reset_persistent_delay_state(void) {
    g_persistent_delay_until = 0;
    g_persistent_delay_done = 0;
}

static int release_active(void *manager, const char *why) {
    if (g_active_rule < 0) return 1;
    int old = g_active_rule;
    if (is_custom_map_id(g_rules[old].target_map)) {
        if (!g_xfade_requested) hide_custom_background();
        restore_original_map_visual();
    }
    if (!g_base_valid) {
        log_line("RELEASED：没有可恢复的原地图记录，直接解除锁定 | old rule[%d] id=%s\n", old, g_rules[old].id);
        g_active_rule = -1;
        g_inactive_since = 0;
        reset_persistent_delay_state();
        return 1;
    }
    if (!change_map_to(manager, g_base_map, g_base_size, 0, 0, "RESTORE")) return 0;
    log_line("RELEASED：条件已失效，已恢复原背景 | rule[%d] id=%s -> base map %s (reason: %s)\n", old, g_rules[old].id, g_base_map, why);
    g_active_rule = -1;
    g_inactive_since = 0;
    g_retry_after = 0;
    reset_persistent_delay_state();
    return 1;
}

static void acquire_rule(void *manager, int idx, DWORD now) {
    SceneRule *rule = &g_rules[idx];
    if (g_active_rule < 0) {
        void *stage = read_static_object(g_fStageInstance);
        void *name = read_object_field(stage, g_offCurrentMapName);
        read_il2cpp_string(name, g_base_map, sizeof(g_base_map));
        g_base_size = manager ? *(float *)((char *)manager + g_offMapSize) : 0.0f;
        g_base_valid = g_base_map[0] != 0;
        log_line("base captured：已记录锁定前的原背景，释放时恢复到这张图 | map=%s mapSize=%.3f (before rule[%d] id=%s)\n",
                 g_base_map, g_base_size, idx, rule->id);
    }
    if (is_custom_map_id(rule->target_map)) {
        if (!show_custom_background(rule->target_map)) {
            log_line("acquire failed：本地自定义背景加载失败，将稍后重试 | rule[%d] id=%s retry_in=%d ms active=%d\n",
                     idx, rule->id, RETRY_AFTER_FAILURE_MS, g_active_rule);
            g_retry_after = now + RETRY_AFTER_FAILURE_MS;
            return;
        }
        if (!g_xfade_requested && !hide_original_map_visual(manager))
            log_line("custom background warning：无法隐藏原地图显示，可能出现两层背景叠加\n");
    } else {
        g_hide_original_retry = 0;
        if (!g_xfade_requested) hide_custom_background();
        /* Restore the hidden current official target before ChangeMap, even during a
           crossfade (custom still covers it).  Otherwise its renderers stay alpha0 /
           its GameObject inactive after ChangeMap, and a later reuse of that cached
           map shows a black/leftover background. */
        restore_original_map_visual();
        if (!change_map_to(manager, rule->target_map, rule->map_size, rule->map_size <= 0.0f,
                           rule->preserve_camera, "SWITCHED")) {
            log_line("acquire failed：换图调用失败，将稍后重试 | rule[%d] id=%s retry_in=%d ms active=%d\n",
                     idx, rule->id, RETRY_AFTER_FAILURE_MS, g_active_rule);
            g_retry_after = now + RETRY_AFTER_FAILURE_MS;
            return;
        }
    }
    log_line("LOCKED rule[%d]：已锁定目标背景 | id=%s priority=%d condition=%s target_map=%s\n",
             idx, rule->id, rule->priority, condition_name(rule->condition), rule->target_map);
    if (g_xfade_requested && !is_custom_map_id(rule->target_map)) { g_hidden_map_go = NULL; g_hidden_map_count = 0; g_hidden_map_by_go = 0; } /* already restored before ChangeMap */
    g_active_rule = idx;
    g_inactive_since = 0;
    g_retry_after = 0;
    reset_persistent_delay_state();
}

static int rule_live(int idx) {
    SceneRule *r = &g_rules[idx];
    switch (r->condition) {
        case COND_ALWAYS: return 1;
        case COND_HAS_ACTIVE_BUFF: return any_qualifying_has_buff(r, r->keyword_value);
        case COND_ROUND_START_STACK_EQ:
            /* round_start_* matches only at round start, but once matched it releases
               when the current buff state no longer satisfies it. It stays off until
               on_round_start() evaluates it again in the next round. */
            if (g_round_match[idx] && !any_qualifying_stack_equals(r, r->keyword_value, r->stack)) {
                g_round_match[idx] = 0;
                log_line("condition released：回合开始条件已不再满足 | rule[%d] id=%s type=round_start_buff_stack_equals\n", idx, r->id);
            }
            return g_round_match[idx];
        case COND_ROUND_START_WITHOUT_BUFF:
            if (g_round_match[idx] && !any_qualifying_without_buff(r, r->keyword_value)) {
                g_round_match[idx] = 0;
                log_line("condition released：回合开始条件已不再满足 | rule[%d] id=%s type=round_start_without_buff\n", idx, r->id);
            }
            return g_round_match[idx];
        case COND_ROUND_END_TRANSITION:
            /* After a transition match, keep it while any qualifying ally still has
               the target buff; release immediately when it no longer does. It is
               no longer cleared automatically just because a new round starts. */
            if (g_transition_match[idx] && !any_qualifying_has_buff(r, r->keyword_value)) {
                g_transition_match[idx] = 0;
                log_line("condition released：回合转化条件已不再满足 | rule[%d] id=%s type=round_end_buff_transition\n", idx, r->id);
            }
            return g_transition_match[idx];
        case COND_SKILL_USE: return g_skill_match[idx];
        default: return 0;
    }
}

static int rule_is_persistent_candidate(int idx) {
    const SceneRule *r = &g_rules[idx];
    if (r->condition == COND_SKILL_USE) return r->skill_persistent != 0; /* skill_use mode=battle */
    return 1; /* always, buff-based, round-start and round-end-transition states */
}

static void run_evaluation(void *manager, DWORD now) {
    if (!g_enabled || !g_battle_ready) return;
    g_xfade_manager = manager;

    if (g_fade_pending) {
        if ((int)(now - g_fade_switch_at) < 0) return;
        int type = g_fade_pending;
        int idx = g_fade_pending_rule;
        g_xfade_manager = manager;
        g_fade_pending = 0;
        g_fade_pending_rule = -1;
        g_fade_switch_at = 0;
        if (type == 1) acquire_rule(manager, idx, now);
        else release_active(manager, "condition no longer satisfied");
        fade_begin_in(now);
        return;
    }
    if (g_fade_resume_at) {
        if ((int)(now - g_fade_resume_at) < 0) return;
        g_fade_resume_at = 0;
    }

    int transitioning = 0;
    if (g_miIsMapTransitioning &&
        !invoke_bool(g_miIsMapTransitioning, manager, NULL, &transitioning, "get_IsMapTransitioning")) {
        return;
    }
    if (transitioning) return;

    g_eval_list = get_models_list();
    update_seen_from();
    int live[MAX_RULES];
    int best = -1;
    int suppressed_fallback = -1;
    int persistent_delay = 0;
    if (g_persistent_delay_until) {
        if ((int)(now - g_persistent_delay_until) < 0) persistent_delay = 1;
        else {
            g_persistent_delay_until = 0;
            g_persistent_delay_done = 1;
            log_line("fallback guard：暂缓窗口结束，重新允许持久条件候选参与选择\n");
        }
    }
    for (int i = 0; i < g_rule_count; i++) {
        live[i] = rule_live(i);
        if (!live[i]) continue;
        if (persistent_delay && rule_is_persistent_candidate(i)) { suppressed_fallback = i; continue; }
        if (best < 0 || g_rules[i].priority > g_rules[best].priority) best = i;
    }
    /* If the next background would be a persistent candidate (always, buff/
       round based, or skill_use mode=battle) and it is not already active,
       delay that switch by PERSISTENT_DELAY_MS. During the delay persistent
       candidates are excluded; a transient skill_use candidate can still take
       over. After the delay expires the persistent candidate is allowed once
       (g_persistent_delay_done); the next successful switch resets the guard. */
    if (best >= 0 && rule_is_persistent_candidate(best) && best != g_active_rule && !g_persistent_delay_done) {
        g_persistent_delay_until = now + PERSISTENT_DELAY_MS;
        log_line("fallback guard：当前最佳候选为持久条件背景，暂缓切换 %d ms | rule[%d] id=%s condition=%s\n",
                 PERSISTENT_DELAY_MS, best, g_rules[best].id, condition_name(g_rules[best].condition));
        g_eval_list = NULL;
        return;
    }
    if (g_active_rule >= 0) {
        int active = g_active_rule;
        if (active >= g_rule_count || !live[active]) {
            if (!g_inactive_since) g_inactive_since = now;
            if ((DWORD)(now - g_inactive_since) >= g_release_hold_ms) {
                if (best >= 0) {
                    log_line("direct handoff：当前规则失效，直接切到仍有效的下一背景（不先回原地图） | new rule[%d] id=%s old rule[%d] id=%s\n",
                             best, g_rules[best].id, active, g_rules[active].id);
                    if (fade_begin_out(1, best, now)) { g_eval_list = NULL; return; }
                    acquire_rule(manager, best, now);
                    fade_begin_in(now);
                } else if (suppressed_fallback >= 0) {
                    /* Always fallback is temporarily suppressed after rapid
                       switches. Keep the previous background instead of
                       releasing to base; wait until the suppression ends or a
                       non-always rule becomes live. */
                    g_eval_list = NULL;
                    return;
                } else {
                    if (fade_begin_out(2, active, now)) { g_eval_list = NULL; return; }
                    release_active(manager, "condition no longer satisfied");
                    fade_begin_in(now);
                }
            }
        } else {
            g_inactive_since = 0;
            if (best >= 0 && best != active && g_rules[best].priority > g_rules[active].priority) {
                log_line("higher-priority：更高优先级规则覆盖当前锁定 | new rule[%d] id=%s old rule[%d] id=%s\n",
                         best, g_rules[best].id, active, g_rules[active].id);
                if (!g_retry_after && fade_begin_out(1, best, now)) { g_eval_list = NULL; return; }
                acquire_rule(manager, best, now);
                fade_begin_in(now);
            }
        }
    } else if (best >= 0) {
        if (g_retry_after && (int)(now - g_retry_after) < 0) {
            g_eval_list = NULL;
            return;
        }
        if (!g_retry_after && fade_begin_out(1, best, now)) { g_eval_list = NULL; return; }
        acquire_rule(manager, best, now);
        fade_begin_in(now);
    }
    g_eval_list = NULL;
}

static int file_exists_w(const wchar_t *path) {
    return path && GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
}

static void write_shutdown_ready_marker(void) {
    HANDLE h = CreateFileW(g_shutdown_ready_path, GENERIC_WRITE,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                           CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD wrote = 0;
        WriteFile(h, "ready\n", 6, &wrote, NULL);
        CloseHandle(h);
    }
}

static void write_map_query_result(const char *text) {
    wchar_t tmp[2100];
    swprintf(tmp, 2100, L"%ls.tmp", g_map_query_result_path);
    HANDLE h = CreateFileW(tmp, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                           NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (h == INVALID_HANDLE_VALUE) return;
    DWORD wrote = 0;
    WriteFile(h, text, (DWORD)strlen(text), &wrote, NULL);
    CloseHandle(h);
    if (!MoveFileExW(tmp, g_map_query_result_path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        DeleteFileW(tmp);
}

/*
 * Diagnostics: the control panel writes map_query.request and waits for
 * map_query.result. The answer is the current StageController._currentMapName,
 * exactly the value accepted by rules.json target_map (no prefix).
 */
static void handle_map_query(void) {
    if (!file_exists_w(g_map_query_request_path)) return;
    DeleteFileW(g_map_query_request_path);

    char result[512];
    char map[96];
    map[0] = 0;
    void *stage = read_static_object(g_fStageInstance);
    void *stage_model = stage ? read_object_field(stage, g_offStageModel) : NULL;
    if (!stage || !stage_model) {
        snprintf(result, sizeof(result), "status=no_battle\n");
        log_line("map query：当前不在战斗场景中，未读取到当前地图\n");
    } else {
        void *name = read_object_field(stage, g_offCurrentMapName);
        read_il2cpp_string(name, map, sizeof(map));
        if (map[0]) {
            snprintf(result, sizeof(result), "status=ok\nmap=%s\n", map);
            log_line("map query：当前战斗背景名称 | map=%s\n", map);
        } else {
            snprintf(result, sizeof(result), "status=no_map\n");
            log_line("map query：当前战斗场景没有地图名称\n");
        }
    }
    write_map_query_result(result);
}

/*
 * Called from the already-hooked LateUpdate when the control panel writes
 * shutdown.request.  Restore the original background, restore all patched
 * entry points and leave a marker for the host: only then may the host call
 * FreeLibrary in this process.  We deliberately never call FreeLibrary here:
 * the current thread is still executing inside this DLL until we return.
 */
static int try_plugin_shutdown(void *manager) {
    cancel_fade_state(1);
    if (g_active_rule >= 0) {
        if (!release_active(manager, "plugin exit requested: restoring original map before unload")) {
            log_line("[exit] 恢复原背景失败（可能正在换图），下一帧将重试\n");
            return 0;
        }
    }
    log_line("[exit] 收到退出请求：已恢复原背景，正在解除全部钩子并准备卸载 DLL\n");
    InterlockedExchange(&g_ready, 0);
    MH_STATUS st = MH_DisableHook(MH_ALL_HOOKS);
    if (st != MH_OK) {
        log_line("[exit] 解除钩子失败（MH_DisableHook=%d），插件保持加载、暂不卸载\n", (int)st);
        InterlockedExchange(&g_ready, 1);
        return 0;
    }
    st = MH_Uninitialize();
    log_line("[exit] 钩子已解除（MH_Uninitialize=%d），通知宿主立即卸载 DLL\n", (int)st);
    write_shutdown_ready_marker();
    if (g_log != INVALID_HANDLE_VALUE) { CloseHandle(g_log); g_log = INVALID_HANDLE_VALUE; }
    return 1;
}

/* ---- detours ------------------------------------------------------------- */

/* GlobalGameManager.FixedUpdate runs in menus too. This lets an unload request
   that arrives outside a battle be serviced without waiting for BattleMapManager.
   When a rule is active we defer to hooked_late_update, which has the manager
   pointer needed to restore the original map on the game thread. */
static void hooked_global_fixed_update(void *self, const void *method) {
    g_orig_global_fixed_update(self, method);
    if (!g_ready) return;
    if (InterlockedCompareExchange(&g_busy, 1, 0) != 0) return;
    if (file_exists_w(g_shutdown_request_path)) {
        DWORD now = GetTickCount();
        if (g_active_rule >= 0) {
            /* If BattleMapManager.LateUpdate has been running recently we are still
               in battle: defer to it because only it has the manager pointer needed
               to restore the original map.  If it has stopped (we are in a menu),
               the leftover active-rule state used to block shutdown forever. */
            if ((DWORD)(now - g_last_late_update_tick) < 1000) {
                InterlockedExchange(&g_busy, 0);
                return;
            }
            log_line("[exit] 退出请求：已在非战斗菜单（BattleMapManager.LateUpdate 已停止），清理残留锁定状态后卸载\n");
            hide_custom_background();
            g_hidden_map_go = NULL; g_hidden_map_count = 0;
            cancel_fade_state(1);
            g_battle_ready = 0; g_in_command = 0; g_active_rule = -1; g_base_valid = 0;
            g_retry_after = 0; g_inactive_since = 0;
        }
        if (try_plugin_shutdown(NULL)) { InterlockedExchange(&g_busy, 0); return; }
    }
    InterlockedExchange(&g_busy, 0);
}

static void hooked_late_update(void *manager, const void *method) {
    g_orig_late_update(manager, method);
    if (!g_ready) return;
    g_last_late_update_tick = GetTickCount();
    if (InterlockedCompareExchange(&g_busy, 1, 0) != 0) return;
    DWORD now = GetTickCount();
    advance_crossfade(now);
    if (g_hide_original_retry && !g_xfade_active && g_active_rule >= 0 &&
        is_custom_map_id(g_rules[g_active_rule].target_map)) {
        if (hide_original_map_visual(manager)) { g_hide_original_retry = 0; log_line("原地图隐藏重试成功\n"); }
    }

    if (file_exists_w(g_shutdown_request_path)) {
        if (try_plugin_shutdown(manager)) {
            InterlockedExchange(&g_busy, 0);
            return;
        }
    }

    handle_map_query();

    if ((DWORD)(now - g_last_reload_check) >= RELOAD_CHECK_MS) {
        g_last_reload_check = now;
        if (runtime_file_changed() && load_runtime_rules()) {
            log_line("runtime reload：游戏线程已检测到运行时配置变化，正在应用新规则\n");
            cancel_fade_state(1);
            if (!g_enabled) {
                release_active(manager, "disabled by settings");
            } else if (g_active_rule >= 0) {
                release_active(manager, "rules changed");
            }
            for (int i = 0; i < g_rule_count; i++) {
                g_round_match[i] = 0; g_transition_match[i] = 0; g_skill_match[i] = 0;
            }
            g_inactive_since = 0;
            g_retry_after = 0;
            g_skill_viewer = NULL;
            if (g_battle_ready) on_round_start("rules reloaded");
        }
    }
    if (!g_enabled) { InterlockedExchange(&g_busy, 0); return; }
    if ((DWORD)(now - g_last_tick) < g_poll_ms) { InterlockedExchange(&g_busy, 0); return; }
    g_last_tick = now;

    void *stage = read_static_object(g_fStageInstance);
    if (!stage) {
        if (g_last_stage_model) { log_line("battle ended：已离开战斗（stage 不可用），清除锁定状态\n"); g_last_stage_model = NULL; }
        hide_custom_background();
        g_hidden_map_go = NULL; g_hidden_map_count = 0; /* stage is going away; do not touch a destroyed map object */
        cancel_fade_state(1);
        g_battle_ready = 0; g_in_command = 0; g_active_rule = -1; g_base_valid = 0;
        InterlockedExchange(&g_busy, 0); return;
    }
    void *stage_model = read_object_field(stage, g_offStageModel);
    if (!stage_model) {
        if (g_last_stage_model) { log_line("battle ended：已离开战斗（stageModel=null），清除锁定状态\n"); g_last_stage_model = NULL; }
        hide_custom_background();
        g_hidden_map_go = NULL; g_hidden_map_count = 0; /* stage is going away; do not touch a destroyed map object */
        cancel_fade_state(1);
        g_battle_ready = 0; g_in_command = 0; g_active_rule = -1; g_base_valid = 0;
        InterlockedExchange(&g_busy, 0); return;
    }
    if (stage_model != g_last_stage_model) {
        log_line("new battle：检测到新的战斗 | stageModel=%p\n", stage_model);
        hide_custom_background();
        g_hidden_map_go = NULL; g_hidden_map_count = 0; /* stage is going away; do not touch a destroyed map object */
        cancel_fade_state(1);
        g_last_stage_model = stage_model;
        g_battle_ready = 0; g_in_command = 0; g_ready_logged = 0;
        g_last_round = -1; g_have_round = 0;
        g_active_rule = -1; g_base_valid = 0; g_base_map[0] = 0;
        g_inactive_since = 0; g_retry_after = 0; g_skill_viewer = NULL;
        g_persistent_delay_until = 0; g_persistent_delay_done = 0;
        for (int i = 0; i < MAX_RULES; i++) { g_round_match[i] = 0; g_transition_match[i] = 0; g_skill_match[i] = 0; }
        seen_clear();
    }

    int phase = *(int *)((char *)stage + g_offPhase);
    if (!g_battle_ready) {
        if (phase != 11) { InterlockedExchange(&g_busy, 0); return; }
        g_battle_ready = 1;
        g_in_command = 1;
        if (invoke_int(g_miGetCurrentRound, stage, NULL, &g_last_round, "StageController.GetCurrentRound"))
            g_have_round = 1;
        log_line("battle ready：已进入可操作阶段（phase=11）；开始评估条件 | stageModel=%p\n", stage_model);
        on_round_start("first round start");
    } else if (phase == 11) {
        int round_now = g_last_round;
        int round_ok = invoke_int(g_miGetCurrentRound, stage, NULL, &round_now, "StageController.GetCurrentRound");
        if (round_ok && (!g_have_round || round_now != g_last_round)) {
            g_last_round = round_now;
            g_have_round = 1;
            g_in_command = 1;
            log_line("new round：进入第 %d 回合命令阶段；重新计算回合开始条件\n", g_last_round);
            on_round_start("round start");
        }
        g_in_command = 1;
    } else {
        g_in_command = 0;
    }

    run_evaluation(manager, now);
    InterlockedExchange(&g_busy, 0);
}

static void hooked_on_end_round(void *stage, const void *method) {
    g_orig_on_end_round(stage, method);
    if (!g_ready || !g_enabled || !g_battle_ready) return;
    if (InterlockedCompareExchange(&g_busy, 1, 0) != 0) return;
    g_eval_list = get_models_list();
    update_seen_from();
    evaluate_transitions_now();
    g_eval_list = NULL;
    InterlockedExchange(&g_busy, 0);
}

static void clear_skill_match(void) {
    for (int i = 0; i < g_rule_count; i++) {
        if (g_rules[i].condition == COND_SKILL_USE && !g_rules[i].skill_persistent)
            g_skill_match[i] = 0;
    }
}

/* mode=coin_only: this rule stops being live as soon as its matched coin ends. */
static void clear_coin_only_at_coin(int coin) {
    for (int i = 0; i < g_rule_count; i++) {
        SceneRule *rule = &g_rules[i];
        if (rule->condition == COND_SKILL_USE && rule->skill_coin_only && rule->coin_index == coin && g_skill_match[i]) {
            g_skill_match[i] = 0;
            log_line("coin_only cleared：指定硬币已结束，清除本次触发 | rule[%d] id=%s coinIndex=%d\n", i, rule->id, coin);
        }
    }
}

/* Resolve acting unit and skill ID from a BattleSkillViewer. */
static int viewer_skill_info(void *viewer, int *skill_id, int *origin_id, int *ally) {
    int sid = g_hasSkillIdField ? *(int *)((char *)viewer + g_offSkillId) : 0;
    if ((!sid || sid <= 0) && g_miGetSkillID) {
        int v = 0;
        if (invoke_int(g_miGetSkillID, viewer, NULL, &v, "BattleSkillViewer.GetSkillID")) sid = v;
    }
    void *action = read_object_field(viewer, g_offViewerAction);
    void *unit = read_object_field(action, g_offActionModel);
    int origin = -1, ya = 0;
    if (unit) { ya = is_ally(unit); origin = get_origin_id(unit); }
    *skill_id = sid;
    *origin_id = origin;
    *ally = ya;
    return sid > 0 && unit != NULL;
}

static void hooked_start_skill(void *viewer, void *action_log, int coin_index, const void *method) {
    g_orig_start_skill(viewer, action_log, coin_index, method);
    if (!g_ready || !g_enabled || !g_battle_ready) return;
    if (InterlockedCompareExchange(&g_busy, 1, 0) != 0) return;
    int sid = 0, origin = -1, ally = 0;
    int ok = viewer_skill_info(viewer, &sid, &origin, &ally);
    if (g_log_skills) {
        log_line("skill observed：检测到技能开始 | actorOrigin=%d skillID=%d coinIndex=%d ally=%d resolved=%d viewer=%p\n",
                 origin, sid, coin_index, ally, ok, viewer);
    }
    if (ok && ally) {
        if (g_skill_viewer && g_skill_viewer != viewer) clear_skill_match();
        g_skill_viewer = viewer;
        g_skill_coin_index = coin_index;
        for (int r = 0; r < g_rule_count; r++) {
            SceneRule *rule = &g_rules[r];
            if (rule->condition == COND_SKILL_USE && rule->skill_id == (unsigned long long)sid &&
                (rule->personality == 0 || rule->personality == origin) &&
                (rule->coin_index < 0 || rule->coin_index == coin_index)) {
                g_skill_match[r] = 1;
                log_line("skill_use matched：技能条件命中 | rule[%d] id=%s actorOrigin=%d skillID=%d coinIndex=%d coinFilter=%d\n",
                         r, rule->id, origin, sid, coin_index, rule->coin_index);
            }
        }
    }
    InterlockedExchange(&g_busy, 0);
}

static void hooked_end_skill(void *viewer, const void *method) {
    g_orig_end_skill(viewer, method);
    if (viewer && g_skill_viewer == viewer) {
        if (!g_ready) { g_skill_viewer = NULL; return; }
        int coin = g_skill_coin_index;
        clear_coin_only_at_coin(coin);
        void *args[1] = { &coin };
        int last = 0;
        int ok = invoke_bool(g_miIsLastCoin, viewer, args, &last, "BattleSkillViewer.IsLastCoin");
        if (!ok || last) {
            log_line("skill view ended：技能已结束（last coin %d），清除本次技能条件 | viewer=%p\n", coin, viewer);
            clear_skill_match();
            g_skill_viewer = NULL;
        } else {
            log_line("skill coin ended：非最后硬币结束，其余 skill_use 条件保持 | coinIndex=%d viewer=%p (not last)\n", coin, viewer);
        }
    }
}

static void hooked_end_viewer(void *viewer, const void *method) {
    g_orig_end_viewer(viewer, method);
    if (viewer && g_skill_viewer == viewer) {
        if (g_ready) log_line("skill viewer ended：技能视图关闭，清除 skill_use 条件 | viewer=%p\n", viewer);
        clear_skill_match();
        g_skill_viewer = NULL;
    } else if (g_ready && g_log_skills) {
        log_line("skill viewer ended：视图关闭（没有正在跟踪的匹配技能） | viewer=%p\n", viewer);
    }
}

/* ---- initialization ------------------------------------------------------ */

static void *find_class_in_images(void **images, size_t count, const char *name) {
    for (size_t i = 0; i < count; i++) {
        void *k = p_class_from_name(images[i], "", name);
        if (k) return k;
    }
    return NULL;
}

/*
 * Dec 2026 game update obfuscates all 234 IL2CPP C API export names in
 * GameAssembly.dll to random 11-character identifiers.  UnityPlayer's
 * UnityMain -> ... -> LoadIl2CPP still contains the canonical names in
 * order as RIP-relative LEA strings.  Recover that order at runtime so the
 * plugin survives this update and future renames without hard-coded RVAs.
 */
static const char *g_il2cpp_obf_names[IL2CPP_API_NAME_COUNT];
static int g_il2cpp_export_map_state; /* 0=not tried, 1=resolved, -1=failed */

static int il2cpp_obf_char(unsigned char c) {
    return (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') ||
           (c >= 'a' && c <= 'z') || c == '_';
}

static size_t il2cpp_scan_body_len(const unsigned char *image, size_t image_size, size_t start) {
    if (start >= image_size) return 0;
    size_t cap = image_size - start;
    if (cap > 0x10000) cap = 0x10000;
    for (size_t i = 0; i + 2 < cap; i++)
        if (image[start + i] == 0xCC && image[start + i + 1] == 0xCC && image[start + i + 2] == 0xCC)
            return i;
    return cap;
}

static size_t il2cpp_scan_lea_target(const unsigned char *image, size_t image_size, size_t ip) {
    if (ip + 7 > image_size) return 0;
    if (!((image[ip] == 0x48 || image[ip] == 0x4C) && image[ip + 1] == 0x8D &&
          (image[ip + 2] & 0xC7) == 0x05)) return 0;
    int32_t disp;
    memcpy(&disp, image + ip + 3, sizeof(disp));
    int64_t target = (int64_t)ip + 7 + (int64_t)disp;
    if (target <= 0 || (size_t)target >= image_size) return 0;
    return (size_t)target;
}

static int il2cpp_scan_call_targets(const unsigned char *image, size_t image_size, size_t start,
                                    size_t *out, int cap) {
    size_t n = il2cpp_scan_body_len(image, image_size, start);
    int used = 0;
    for (size_t i = 0; i + 5 <= n; i++) {
        size_t ip = start + i;
        if (image[ip] != 0xE8) continue;
        int32_t disp;
        memcpy(&disp, image + ip + 1, sizeof(disp));
        int64_t target = (int64_t)ip + 5 + (int64_t)disp;
        if (target <= 0 || (size_t)target >= image_size) continue;
        if (used < cap) out[used++] = (size_t)target;
    }
    return used;
}

static int il2cpp_scan_body_has_ascii(const unsigned char *image, size_t image_size,
                                      size_t start, const char *needle) {
    size_t n = il2cpp_scan_body_len(image, image_size, start);
    size_t nl = strlen(needle);
    for (size_t i = 0; i + 7 <= n; i++) {
        size_t t = il2cpp_scan_lea_target(image, image_size, start + i);
        if (t && t + nl < image_size && !memcmp(image + t, needle, nl)) return 1;
    }
    return 0;
}

static void il2cpp_scan_collect_obf(const unsigned char *image, size_t image_size, size_t start,
                                    const char **out, int cap, int *used) {
    size_t n = il2cpp_scan_body_len(image, image_size, start);
    for (size_t i = 0; i + 7 <= n; i++) {
        size_t t = il2cpp_scan_lea_target(image, image_size, start + i);
        if (!t || t + 12 > image_size) continue;
        int ok = 1;
        for (int j = 0; j < 11; j++) if (!il2cpp_obf_char(image[t + j])) { ok = 0; break; }
        if (!ok || image[t + 11] != 0) continue;
        int seen = 0;
        for (int j = 0; j < *used; j++) if (!strcmp(out[j], (const char *)image + t)) { seen = 1; break; }
        if (!seen && *used < cap) out[(*used)++] = (const char *)image + t;
    }
}

static int resolve_obfuscated_il2cpp_exports(void) {
    HMODULE unity = GetModuleHandleW(L"UnityPlayer.dll");
    if (!unity) return 0;
    const unsigned char *image = (const unsigned char *)unity;
    if (image[0] != 'M' || image[1] != 'Z') return 0;
    int32_t pe_off;
    memcpy(&pe_off, image + 0x3C, sizeof(pe_off));
    if (pe_off <= 0 || (size_t)pe_off + sizeof(IMAGE_NT_HEADERS64) > 0x1000) return 0;
    if (*(const DWORD *)(image + pe_off) != IMAGE_NT_SIGNATURE) return 0;
    const IMAGE_NT_HEADERS64 *nt = (const IMAGE_NT_HEADERS64 *)(image + pe_off);
    size_t image_size = nt->OptionalHeader.SizeOfImage;
    if (image_size < 0x1000) return 0;

    const unsigned char *unity_main = (const unsigned char *)GetProcAddress(unity, "UnityMain");
    if (!unity_main || unity_main < image || unity_main >= image + image_size) return 0;
    size_t unity_main_rva = (size_t)(unity_main - image);

    size_t cal1[64], cal2[1024], cal3[256];
    int n1 = il2cpp_scan_call_targets(image, image_size, unity_main_rva, cal1, 64);
    if (n1 < 1) return 0;
    size_t body_rva = cal1[0];
    int n2 = il2cpp_scan_call_targets(image, image_size, body_rva, cal2, 1024);
    size_t impl_rva = 0;
    for (int i = 0; i < n2; i++)
        if (il2cpp_scan_body_has_ascii(image, image_size, cal2[i], "il2cpp_data")) { impl_rva = cal2[i]; break; }
    if (!impl_rva) return 0;
    int n3 = il2cpp_scan_call_targets(image, image_size, impl_rva, cal3, 256);
    if (n3 < 2) return 0;
    size_t load_rva = cal3[1];

    int used = 0;
    il2cpp_scan_collect_obf(image, image_size, load_rva, g_il2cpp_obf_names, IL2CPP_API_NAME_COUNT, &used);
    int nc = il2cpp_scan_call_targets(image, image_size, load_rva, cal3, 256);
    for (int i = 0; i < nc; i++)
        il2cpp_scan_collect_obf(image, image_size, cal3[i], g_il2cpp_obf_names, IL2CPP_API_NAME_COUNT, &used);
    if (used != IL2CPP_API_NAME_COUNT) {
        log_line("IL2CPP API 映射失败：LoadIl2CPP 读到的混淆导出数为 %d，应为 %d\n", used, IL2CPP_API_NAME_COUNT);
        return 0;
    }
    log_line("IL2CPP API 映射就绪：已从 UnityPlayer.LoadIl2CPP 解析 %d 个混淆导出\n", used);
    return 1;
}

static void *il2cpp_api_ptr(const char *canonical) {
    if (g_il2cpp_export_map_state == 1) {
        for (int i = 0; i < IL2CPP_API_NAME_COUNT; i++) {
            if (!strcmp(g_il2cpp_api_names[i], canonical)) {
                return (void *)GetProcAddress(g_game, g_il2cpp_obf_names[i]);
            }
        }
    }
    return (void *)GetProcAddress(g_game, canonical); /* old, unobfuscated builds */
}

static DWORD WINAPI worker(void *unused) {
    (void)unused;
    wchar_t module_path[2048];
    DWORD n = GetModuleFileNameW(g_self, module_path, 2048);
    if (!n || n >= 2040) return 1;
    wchar_t dir[2048];
    wcscpy(dir, module_path);
    wchar_t *slash = wcsrchr(dir, L'\\');
    if (slash) *slash = 0;
    swprintf(g_runtime_path, 2048, L"%ls\\runtime_rules.tsv", dir);
    swprintf(g_shutdown_request_path, 2048, L"%ls\\shutdown.request", dir);
    swprintf(g_shutdown_ready_path, 2048, L"%ls\\shutdown.ready", dir);
    swprintf(g_map_query_request_path, 2048, L"%ls\\map_query.request", dir);
    swprintf(g_map_query_result_path, 2048, L"%ls\\map_query.result", dir);
    swprintf(g_custom_bg_dir, 2048, L"%ls\\custom_backgrounds", dir);
    DeleteFileW(g_shutdown_request_path);
    DeleteFileW(g_shutdown_ready_path);
    DeleteFileW(g_map_query_request_path);
    DeleteFileW(g_map_query_result_path);
    wchar_t log_dir[2048], log_path[2048];
    swprintf(log_dir, 2048, L"%ls\\logs", dir);
    CreateDirectoryW(log_dir, NULL);
    swprintf(log_path, 2048, L"%ls\\native.log", log_dir);
    g_log = CreateFileW(log_path, GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (g_log == INVALID_HANDLE_VALUE) return 2;
    log_line("BattleSceneSwitch 原生插件 2.1.0 已载入 | pid=%lu module=%ls\n", GetCurrentProcessId(), module_path);
    log_line("说明：以下每条为一次状态变化；关键事件会写明“发生了什么 → 涉及规则 → 结果”。指针地址每次启动变化，仅用于排错。\n");
    log_line("运行时规则文件：%ls\n", g_runtime_path);

    for (int i = 0; i < 2400; i++) { /* 最长约 10 分钟，适配先开面板再启动游戏 */
        g_game = GetModuleHandleW(L"GameAssembly.dll");
        if (g_game && !g_il2cpp_export_map_state) {
            g_il2cpp_export_map_state = resolve_obfuscated_il2cpp_exports() ? 1 : -1;
            if (g_il2cpp_export_map_state < 0)
                log_line("IL2CPP API 导出名映射失败（可能导出名已混淆或被更新修改），尝试按旧名称解析。\n");
        }
        p_domain_get = g_game ? (fn_domain_get)il2cpp_api_ptr("il2cpp_domain_get") : NULL;
        if (p_domain_get && p_domain_get()) break;
        if (i == 120) log_line("IL2CPP 域尚未就绪，继续等待游戏完成初始化...\n");
        Sleep(250);
    }
    if (!g_game || !p_domain_get || !p_domain_get()) { log_line("IL2CPP 域尚未就绪，初始化中止（等待约 10 分钟后游戏仍未完成加载）。\n"); return 3; }

    p_get_assemblies = (fn_get_assemblies)il2cpp_api_ptr("il2cpp_domain_get_assemblies");
    p_thread_attach = (fn_thread_attach)il2cpp_api_ptr("il2cpp_thread_attach");
    p_assembly_image = (fn_assembly_image)il2cpp_api_ptr("il2cpp_assembly_get_image");
    p_class_from_name = (fn_class_from_name)il2cpp_api_ptr("il2cpp_class_from_name");
    p_class_parent = (fn_class_parent)il2cpp_api_ptr("il2cpp_class_get_parent");
    p_class_field = (fn_class_field)il2cpp_api_ptr("il2cpp_class_get_field_from_name");
    p_field_offset = (fn_field_offset)il2cpp_api_ptr("il2cpp_field_get_offset");
    p_field_static_get = (fn_field_static_get)il2cpp_api_ptr("il2cpp_field_static_get_value");
    p_get_methods = (fn_get_methods)il2cpp_api_ptr("il2cpp_class_get_methods");
    p_method_name = (fn_method_name)il2cpp_api_ptr("il2cpp_method_get_name");
    p_method_argc = (fn_method_argc)il2cpp_api_ptr("il2cpp_method_get_param_count");
    p_method_flags = (fn_method_flags)il2cpp_api_ptr("il2cpp_method_get_flags");
    p_method_get_param = (fn_method_param)il2cpp_api_ptr("il2cpp_method_get_param");
    p_type_get_name = (fn_type_name)il2cpp_api_ptr("il2cpp_type_get_name");
    p_runtime_invoke = (fn_runtime_invoke)il2cpp_api_ptr("il2cpp_runtime_invoke");
    p_string_new = (fn_string_new)il2cpp_api_ptr("il2cpp_string_new");
    p_object_unbox = (fn_object_unbox)il2cpp_api_ptr("il2cpp_object_unbox");
    p_object_get_class = (fn_object_get_class)il2cpp_api_ptr("il2cpp_object_get_class");
    p_assignable = (fn_assignable)il2cpp_api_ptr("il2cpp_class_is_assignable_from");
    p_object_get_virtual_method = (fn_object_get_virtual_method)il2cpp_api_ptr("il2cpp_object_get_virtual_method");
    p_class_get_type = (fn_class_get_type)il2cpp_api_ptr("il2cpp_class_get_type");
    p_type_get_object = (fn_type_get_object)il2cpp_api_ptr("il2cpp_type_get_object");
    p_object_new = (fn_object_new)il2cpp_api_ptr("il2cpp_object_new");
    if (!p_get_assemblies || !p_thread_attach || !p_assembly_image || !p_class_from_name ||
        !p_class_parent || !p_class_field || !p_field_offset || !p_field_static_get ||
        !p_get_methods || !p_method_name || !p_method_argc || !p_method_flags ||
        !p_runtime_invoke || !p_string_new || !p_object_unbox || !p_object_get_class ||
        !p_assignable || !p_object_get_virtual_method) {
        log_line("one or more IL2CPP API exports are missing; aborting init.\n");
        return 4;
    }

    void *domain = p_domain_get();
    void *thread = p_thread_attach(domain);
    size_t count = 0;
    void **assemblies = p_get_assemblies(domain, &count);
    if (!assemblies || count == 0 || count > 4096) { log_line("unexpected assembly count\n"); return 5; }
    void **images = (void **)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, count * sizeof(void *));
    if (!images) return 6;
    for (size_t i = 0; i < count; i++) images[i] = p_assembly_image(assemblies[i]);
    log_line("IL2CPP attached=%p images=%zu\n", thread, count);

    g_kStage = find_class_in_images(images, count, "StageController");
    g_kMap = find_class_in_images(images, count, "BattleMapManager");
    g_kMapPreset = find_class_in_images(images, count, "BattleMapPreset");
    g_kBom = find_class_in_images(images, count, "BattleObjectManager");
    g_kBattleUnit = find_class_in_images(images, count, "BattleUnitModel");
    g_kUnit = find_class_in_images(images, count, "UnitModel");
    g_kAlly = find_class_in_images(images, count, "BattleUnitModel_Ally");
    g_kBuff = find_class_in_images(images, count, "BuffDetail");
    g_kKeyword = find_class_in_images(images, count, "BUFF_UNIQUE_KEYWORD");
    g_kSkillViewer = find_class_in_images(images, count, "BattleSkillViewer");
    g_kActionModel = find_class_in_images(images, count, "BattleActionModel");
    if (!g_kStage || !g_kMap || !g_kMapPreset || !g_kBom || !g_kBattleUnit || !g_kUnit || !g_kAlly || !g_kBuff ||
        !g_kKeyword || !g_kSkillViewer || !g_kActionModel) {
        log_line("class lookup failed stage=%p map=%p mapPreset=%p bom=%p unit=%p unitBase=%p ally=%p buff=%p keyword=%p viewer=%p action=%p\n",
                 g_kStage, g_kMap, g_kMapPreset, g_kBom, g_kBattleUnit, g_kUnit, g_kAlly, g_kBuff, g_kKeyword,
                 g_kSkillViewer, g_kActionModel);
        return 7;
    }

    g_fStageInstance = field_of(g_kStage, "_instance");
    g_fBomInstance = field_of(g_kBom, "_instance");
    int ok = 0;
    g_offStageModel = offset_of_field(g_kStage, "_stageModel", &ok);
    g_offWaveCount = offset_of_field(g_kStage, "_waveCount", &ok);
    g_offPhase = offset_of_field(g_kStage, "_phase", &ok);
    g_offCurrentMapName = offset_of_field(g_kStage, "_currentMapName", &ok);
    g_offMapSize = offset_of_field(g_kMap, "_currentMapSize", &ok);
    g_offBuffDetail = offset_of_field(g_kBattleUnit, "_buffDetail", &ok);
    g_hasOriginField = 0;
    g_offOriginID = offset_of_field(g_kBattleUnit, "_originID", &g_hasOriginField);
    g_hasSkillIdField = 0;
    g_offSkillId = offset_of_field(g_kSkillViewer, "curSkillID", &g_hasSkillIdField);
    g_offViewerAction = offset_of_field(g_kSkillViewer, "CurrentActionModel", &ok);
    g_offActionModel = offset_of_field(g_kActionModel, "_model", &ok);
    if (!g_fStageInstance || !g_fBomInstance || !g_offStageModel || !g_offWaveCount || !g_offPhase ||
        !g_offCurrentMapName || !g_offMapSize || !g_offBuffDetail || !g_offViewerAction || !g_offActionModel) {
        log_line("field lookup failed: stageInst=%p bomInst=%p stageModel=%zu waveCount=%zu phase=%zu currentMap=%zu mapSize=%zu buffDetail=%zu viewerAction=%zu actionModel=%zu\n",
                 g_fStageInstance, g_fBomInstance, g_offStageModel, g_offWaveCount, g_offPhase,
                 g_offCurrentMapName, g_offMapSize, g_offBuffDetail, g_offViewerAction, g_offActionModel);
        return 8;
    }

    g_miLateUpdate = find_method(g_kMap, "LateUpdate", 0);
    g_miOnEndRound = find_method(g_kStage, "OnEndRound", 0);
    g_miGetModels = find_method(g_kBom, "GetModelList", 0);
    g_miHasBuff = find_method(g_kBuff, "HasActivatedBuff", 2);
    g_miGetStack = find_stack_method(g_kBuff);
    g_miGetCurrentRound = find_method(g_kStage, "GetCurrentRound", 0);
    g_miChangeMap = find_method(g_kMap, "ChangeMap", 4);
    g_miCheckMap = find_method(g_kMap, "CheckContainsMap", 1);
    g_miPreloadMap = find_method(g_kMap, "PreloadAndAddMap", 3);
    g_miTryJsonSize = find_method(g_kMap, "TryGetCurrentWaveJsonMapSize", 1);
    g_miIsMapTransitioning = find_method(g_kMap, "get_IsMapTransitioning", 0);
    g_miGetCurrentMapPreset = find_method(g_kMap, "GetCurrentMapPreset", 0);
    g_miGetSpriteRenderers = find_method(g_kMapPreset, "GetSpriteRenderers", 0);
    g_miFinishMapTransition = find_method(g_kMap, "FinishMapTransition", 0);
    g_miOriginId = find_method(g_kUnit, "GetOriginUnitID", 0);
    g_miStartSkill = find_method(g_kSkillViewer, "StartSkillAction", 2);
    g_miEndSkill = find_method(g_kSkillViewer, "EndSkillAction", 0);
    g_miEndViewer = find_method(g_kSkillViewer, "EndViewer", 0);
    g_miGetSkillID = find_method(g_kSkillViewer, "GetSkillID", 0);
    g_miIsLastCoin = find_method(g_kSkillViewer, "IsLastCoin", 1);
    log_line("methods late=%p endRound=%p models=%p buff=%p stack=%p change=%p check=%p preload=%p json=%p trans=%p origin=%p\n",
             g_miLateUpdate, g_miOnEndRound, g_miGetModels, g_miHasBuff, g_miGetStack, g_miChangeMap,
             g_miCheckMap, g_miPreloadMap, g_miTryJsonSize, g_miIsMapTransitioning, g_miOriginId);
    log_line("skill methods start=%p end=%p endViewer=%p getID=%p isLastCoin=%p offsets skillID=%zu viewerAction=%zu actionModel=%zu hasSkillField=%d\n",
             g_miStartSkill, g_miEndSkill, g_miEndViewer, g_miGetSkillID, g_miIsLastCoin, g_offSkillId,
             g_offViewerAction, g_offActionModel, g_hasSkillIdField);
    if (!g_miLateUpdate || !g_miOnEndRound || !g_miGetModels || !g_miHasBuff || !g_miGetStack ||
        !g_miChangeMap || !g_miCheckMap || !g_miPreloadMap || !g_miTryJsonSize || !g_miIsMapTransitioning ||
        !g_miGetCurrentMapPreset || !g_miGetSpriteRenderers || !g_miFinishMapTransition ||
        !g_miStartSkill || !g_miEndSkill || !g_miEndViewer || !g_miIsLastCoin || !g_miGetCurrentRound) {
        log_line("required method lookup failed; hook not installed\n");
        return 9;
    }

    init_custom_background_support(images, count);
    init_global_manager_support(images, count);

    if (!load_runtime_rules()) {
        log_line("no usable runtime rules; hook will install but do nothing until runtime_rules.tsv arrives.\n");
    } else {
        WIN32_FILE_ATTRIBUTE_DATA fad;
        if (GetFileAttributesExW(g_runtime_path, GetFileExInfoStandard, &fad)) {
            g_runtime_ftime = fad.ftLastWriteTime;
            g_runtime_size = fad.nFileSizeLow;
        }
    }

    void *target_late = NULL, *target_end = NULL, *target_start = NULL, *target_endskill = NULL, *target_endviewer = NULL;
    void *target_global_fixed = NULL;
    if (g_miGlobalFixedUpdate) memcpy(&target_global_fixed, g_miGlobalFixedUpdate, sizeof(target_global_fixed));
    memcpy(&target_late, g_miLateUpdate, sizeof(target_late));
    memcpy(&target_end, g_miOnEndRound, sizeof(target_end));
    memcpy(&target_start, g_miStartSkill, sizeof(target_start));
    memcpy(&target_endskill, g_miEndSkill, sizeof(target_endskill));
    memcpy(&target_endviewer, g_miEndViewer, sizeof(target_endviewer));
    log_line("hook targets late=%p endRound=%p startSkill=%p endSkill=%p endViewer=%p globalFixedUpdate=%p\n",
             target_late, target_end, target_start, target_endskill, target_endviewer, target_global_fixed);
    MH_STATUS st = MH_Initialize();
    if (st != MH_OK && st != MH_ERROR_ALREADY_INITIALIZED) { log_line("MH_Initialize=%d\n", st); return 10; }
    st = MH_CreateHook(target_late, (LPVOID)hooked_late_update, (LPVOID *)&g_orig_late_update);
    if (st != MH_OK) { log_line("MH_CreateHook(LateUpdate)=%d\n", st); return 11; }
    st = MH_CreateHook(target_end, (LPVOID)hooked_on_end_round, (LPVOID *)&g_orig_on_end_round);
    if (st != MH_OK) { log_line("MH_CreateHook(OnEndRound)=%d\n", st); return 11; }
    st = MH_CreateHook(target_start, (LPVOID)hooked_start_skill, (LPVOID *)&g_orig_start_skill);
    if (st != MH_OK) { log_line("MH_CreateHook(StartSkillAction)=%d\n", st); return 11; }
    st = MH_CreateHook(target_endskill, (LPVOID)hooked_end_skill, (LPVOID *)&g_orig_end_skill);
    if (st != MH_OK) { log_line("MH_CreateHook(EndSkillAction)=%d\n", st); return 11; }
    st = MH_CreateHook(target_endviewer, (LPVOID)hooked_end_viewer, (LPVOID *)&g_orig_end_viewer);
    if (st != MH_OK) { log_line("MH_CreateHook(EndViewer)=%d\n", st); return 11; }
    if (target_global_fixed) {
        st = MH_CreateHook(target_global_fixed, (LPVOID)hooked_global_fixed_update, (LPVOID *)&g_orig_global_fixed_update);
        if (st != MH_OK) {
            log_line("warning：GlobalGameManager.FixedUpdate 钩子创建失败（%d）；菜单中退出仍可能等待战斗帧。\n", (int)st);
            target_global_fixed = NULL;
        }
    } else {
        log_line("warning：未找到 GlobalGameManager.FixedUpdate；菜单中退出可能等待战斗帧。\n");
    }
    MH_EnableHook(target_late);
    MH_EnableHook(target_end);
    MH_EnableHook(target_start);
    MH_EnableHook(target_endskill);
    MH_EnableHook(target_endviewer);
    if (target_global_fixed) MH_EnableHook(target_global_fixed);
    g_last_reload_check = GetTickCount();
    InterlockedExchange(&g_ready, 1);
    log_line("READY：初始化完成，%d 个钩子已启用；等待进入战斗并命中条件。\n", target_global_fixed ? 6 : 5);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved) {
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) {
        g_self = instance;
        DisableThreadLibraryCalls(instance);
        InitializeCriticalSection(&g_log_lock);
        g_log_lock_ready = 1;
        HANDLE h = CreateThread(NULL, 0, worker, NULL, 0, NULL);
        if (h) CloseHandle(h);
    }
    return TRUE;
}
