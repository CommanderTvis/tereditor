// A small, blittable C ABI over libghostty-vt for the Skia renderer. libghostty-vt's own API uses
// sized structs and opaque iterators that change between unreleased revisions; this file is the only
// code that tracks them. The managed side holds one lock around every call: writes come from the parsing thread,
// everything else from the UI thread.
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <ghostty/vt.h>

#ifdef __EMSCRIPTEN__
#include <malloc.h>
// libghostty-vt's default allocator grows WebAssembly memory itself, behind the back of Emscripten's heap. Every object
// must be created with GAV_ALLOCATOR.
static void *wasm_alloc(void *ctx, size_t len, uint8_t alignment, uintptr_t ra) {
    (void)ctx; (void)ra;
    return memalign((size_t)1 << alignment, len);
}
static bool wasm_resize(void *ctx, void *memory, size_t len, uint8_t alignment, size_t next, uintptr_t ra) {
    (void)ctx; (void)memory; (void)alignment; (void)ra;
    return next <= len;
}
static void *wasm_remap(void *ctx, void *memory, size_t len, uint8_t alignment, size_t next, uintptr_t ra) {
    (void)ctx; (void)memory; (void)len; (void)alignment; (void)next; (void)ra;
    return NULL;
}
static void wasm_free(void *ctx, void *memory, size_t len, uint8_t alignment, uintptr_t ra) {
    (void)ctx; (void)len; (void)alignment; (void)ra;
    free(memory);
}
static const GhosttyAllocatorVtable wasm_vtable = { wasm_alloc, wasm_resize, wasm_remap, wasm_free };
static const GhosttyAllocator wasm_allocator = { NULL, &wasm_vtable };
#define GAV_ALLOCATOR (&wasm_allocator)
#else
#define GAV_ALLOCATOR NULL
#endif

#if defined(_WIN32)
#define GAV_API __declspec(dllexport)
#else
#define GAV_API __attribute__((visibility("default")))
#endif

typedef void (*gav_vt_write_cb)(void *context, const uint8_t *data, size_t len);
void gav_vt_install_clipboard(GhosttyTerminal terminal);

enum {
    GAV_CELL_BOLD = 1 << 0, GAV_CELL_ITALIC = 1 << 1, GAV_CELL_FAINT = 1 << 2, GAV_CELL_BLINK = 1 << 3,
    GAV_CELL_INVERSE = 1 << 4, GAV_CELL_INVISIBLE = 1 << 5, GAV_CELL_STRIKETHROUGH = 1 << 6,
    GAV_CELL_OVERLINE = 1 << 7, GAV_CELL_SELECTED = 1 << 8,
    // Bit 9 is the managed side's hover mark. The cell carries an OSC 8 hyperlink; gav_vt_hyperlink reads its URI.
    GAV_CELL_HYPERLINK = 1 << 10,
};

// Colors are 0xAARRGGBB; a zero alpha means the terminal's default color.
typedef struct {
    uint32_t text;      // offset of the cell's code points in the frame's text buffer
    uint16_t length;    // code point count; 0 for an empty cell
    uint8_t wide;       // GhosttyCellWide
    uint8_t underline;  // GHOSTTY_SGR_UNDERLINE_*
    uint32_t foreground;
    uint32_t background;
    uint32_t underline_color;
    uint16_t flags;
    uint16_t row_wrapped; // only populated on the first cell of each row
} gav_vt_cell;

// A Kitty image on screen, in the pixels of the cell size set by the last resize.
typedef struct {
    uint64_t generation; // changes whenever the image's pixels do
    uint32_t id;
    int32_t layer;       // GhosttyImageLayer
    int32_t column, row; // of the top-left cell; negative when partly scrolled off
    uint32_t offset_x, offset_y, width, height;
    uint32_t source_x, source_y, source_width, source_height;
} gav_vt_image;

typedef struct {
    uint16_t columns, rows;
    uint32_t background, foreground, cursor_color;
    uint16_t cursor_x, cursor_y;
    uint8_t cursor_visible, cursor_blinking, cursor_style, cursor_wide_tail;
    uint8_t dirty, alternate_screen, mouse_tracking, reserved;
    uint64_t scroll_total, scroll_offset, scroll_length;
    const gav_vt_cell *cells;
    const uint32_t *text;
    const gav_vt_image *images; // in drawing order within a layer
    size_t image_count;
} gav_vt_frame;

#define GAV_FAILED_COMMANDS 256

typedef struct {
    GhosttyTerminal terminal;
    GhosttyRenderState render;
    GhosttyRenderStateRowIterator rows;
    GhosttyRenderStateRowCells row_cells;
    GhosttyKeyEncoder keys;
    GhosttyKeyEvent key;
    GhosttyMouseEncoder mouse;
    GhosttyMouseEvent mouse_event;
    GhosttySelectionGesture gesture;
    GhosttySelectionGestureEvent gesture_events[3];
    gav_vt_write_cb write;
    gav_vt_write_cb copy;
    void (*prompt)(void *context, uint8_t active);
    void *context;
    uint32_t cell_width, cell_height;
    gav_vt_cell *cells;
    size_t cell_capacity;
    uint32_t *text;
    size_t text_capacity;
    GhosttyRenderStateImageIterator image_iterator;
    gav_vt_image *images;
    size_t image_capacity;
    bool option_as_alt;
    bool triple_output;
    // Whether the theme's background is light, for the color scheme report (CSI ? 996 n).
    bool light_background;
    char xtversion[64];
    // When the last selection press happened; zero before the first one.
    uint64_t pressed_ns;
    // OSC 133: the command line being typed, the command running, and the command lines of commands that failed.
    GhosttyTrackedGridRef input_line, running_line;
    GhosttyTrackedGridRef failed[GAV_FAILED_COMMANDS];
    size_t failed_count;
} gav_vt;

static uint32_t argb(GhosttyColorRgb color) { return 0xFF000000u | (uint32_t)color.r << 16 | (uint32_t)color.g << 8 | color.b; }
static GhosttyColorRgb rgb(uint32_t value) { return (GhosttyColorRgb){ (uint8_t)(value >> 16), (uint8_t)(value >> 8), (uint8_t)value }; }
static uint32_t resolve(GhosttyStyleColor color, const GhosttyRenderStateColors *colors) {
    switch (color.tag) {
        case GHOSTTY_STYLE_COLOR_RGB: return argb(color.value.rgb);
        case GHOSTTY_STYLE_COLOR_PALETTE: return argb(colors->palette[color.value.palette]);
        default: return 0;
    }
}

GAV_API void gav_vt_set_prompt(gav_vt *vt, void (*prompt)(void *context, uint8_t active)) { vt->prompt = prompt; }

// Marks the time a clipboard prompt keeps the parsing thread inside a write; userdata is the terminal's own.
void gav_vt_prompting(void *userdata, bool active) {
    gav_vt *vt = userdata;
    if (vt->prompt) vt->prompt(vt->context, active);
}

static void write_pty(GhosttyTerminal terminal, void *userdata, const uint8_t *data, size_t len) {
    (void)terminal;
    gav_vt *vt = userdata;
    if (vt->write && len) vt->write(vt->context, data, len);
}

// XTWINOPS size reports, which image programs read to size their pictures in cells.
static bool report_size(GhosttyTerminal terminal, void *userdata, GhosttySizeReportSize *size) {
    gav_vt *vt = userdata;
    ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_COLS, &size->columns);
    ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_ROWS, &size->rows);
    size->cell_width = vt->cell_width;
    size->cell_height = vt->cell_height;
    return true;
}

// What programs read to tell this terminal from others. The Ghostty app answered the same, so a program that
// recognizes Ghostty (Kitty graphics and keyboard, synchronized output) recognizes this terminal.
static GhosttyString report_xtversion(GhosttyTerminal terminal, void *userdata) {
    (void)terminal;
    gav_vt *vt = userdata;
    int length = snprintf(vt->xtversion, sizeof vt->xtversion, "ghostty %s", ghostty_version());
    return (GhosttyString){ (const uint8_t *)vt->xtversion, length > 0 && (size_t)length < sizeof vt->xtversion ? (size_t)length : 0 };
}

// A VT220 with color, and clipboard access where a program's OSC 52 reaches one, as the Ghostty app reported itself
// (CSI ? 62 ; 22 ; 52 c, CSI > 1 ; 10 ; 0 c).
static bool report_attributes(GhosttyTerminal terminal, void *userdata, GhosttyDeviceAttributes *attributes) {
    (void)terminal;
#ifdef __APPLE__
    bool clipboard = true;
#else
    bool clipboard = ((gav_vt *)userdata)->copy != NULL;
#endif
    attributes->primary.conformance_level = GHOSTTY_DA_CONFORMANCE_VT220;
    attributes->primary.features[attributes->primary.num_features++] = GHOSTTY_DA_FEATURE_ANSI_COLOR;
    if (clipboard) attributes->primary.features[attributes->primary.num_features++] = GHOSTTY_DA_FEATURE_CLIPBOARD;
    attributes->secondary.device_type = GHOSTTY_DA_DEVICE_TYPE_VT220;
    attributes->secondary.firmware_version = 10;
    (void)userdata;
    return true;
}

static bool report_color_scheme(GhosttyTerminal terminal, void *userdata, GhosttyColorScheme *scheme) {
    (void)terminal;
    *scheme = ((gav_vt *)userdata)->light_background ? GHOSTTY_COLOR_SCHEME_LIGHT : GHOSTTY_COLOR_SCHEME_DARK;
    return true;
}

// Fills width and height from a PNG, and its pixels as 8-bit unpremultiplied RGBA when rgba is not null.
typedef uint8_t (*gav_png_decoder)(const uint8_t *data, size_t len, uint32_t *width, uint32_t *height, uint8_t *rgba);
static gav_png_decoder png_decoder;

static bool decode_png(void *userdata, const GhosttyAllocator *allocator, const uint8_t *data, size_t len, GhosttySysImage *out) {
    (void)userdata;
    uint32_t width = 0, height = 0;
    if (!png_decoder(data, len, &width, &height, NULL)) return false;
    size_t size = (size_t)width * height * 4;
    uint8_t *pixels = ghostty_alloc(allocator, size);
    if (!pixels) return false;
    if (!png_decoder(data, len, &width, &height, pixels)) { ghostty_free(allocator, pixels, size); return false; }
    out->width = width;
    out->height = height;
    out->data = pixels;
    out->data_len = size;
    return true;
}

// One decoder serves every terminal of the process.
GAV_API void gav_vt_set_png_decoder(gav_png_decoder decoder) {
    png_decoder = decoder;
    ghostty_sys_set(GHOSTTY_SYS_OPT_DECODE_PNG, (const void *)decode_png);
}

// Kitty graphics, as the Ghostty app sets them: images sent inline, or named by a file, a temporary file or shared memory.
// A limit of zero turns the protocol off.
GAV_API void gav_vt_set_images(gav_vt *vt, uint64_t limit, const uint8_t *temporary, size_t length) {
    bool yes = true;
    GhosttyString directory = { temporary, length };
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_STORAGE_LIMIT, &limit);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_FILE, &yes);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_TEMP_FILE, &directory);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_MEDIUM_SHARED_MEM, &yes);
}

// The stored pixels of an image, valid until the next write. False once it is gone or replaced.
GAV_API bool gav_vt_image_pixels(gav_vt *vt, uint32_t id, uint64_t generation, uint32_t *width, uint32_t *height, int32_t *format,
    const uint8_t **data, size_t *length) {
    GhosttyKittyGraphics graphics = NULL;
    if (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_KITTY_GRAPHICS, &graphics) != GHOSTTY_SUCCESS || !graphics) return false;
    GhosttyKittyGraphicsImage image = ghostty_kitty_graphics_image(graphics, id);
    if (!image) return false;
    uint64_t current = 0;
    GhosttyKittyImageFormat stored = 0;
    GhosttyString pixels = { 0 };
    if (ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_GENERATION, &current) != GHOSTTY_SUCCESS || current != generation ||
        ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_WIDTH, width) != GHOSTTY_SUCCESS ||
        ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_HEIGHT, height) != GHOSTTY_SUCCESS ||
        ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_FORMAT, &stored) != GHOSTTY_SUCCESS ||
        ghostty_kitty_graphics_image_get(image, GHOSTTY_KITTY_GRAPHICS_IMAGE_DATA_PIXELS, &pixels) != GHOSTTY_SUCCESS) return false;
    *format = (int32_t)stored;
    *data = pixels.ptr;
    *length = pixels.len;
    return true;
}

// Advances playing animations; the delay until the next frame, or -1 when none plays.
GAV_API int64_t gav_vt_animate(gav_vt *vt, uint64_t now_ms) {
    GhosttyKittyGraphics graphics = NULL;
    uint64_t next = 0;
    if (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_KITTY_GRAPHICS, &graphics) != GHOSTTY_SUCCESS || !graphics ||
        ghostty_kitty_graphics_animation_tick(graphics, now_ms, &next) != GHOSTTY_SUCCESS) return -1;
    return next > now_ms ? (int64_t)(next - now_ms) : 0;
}

static void untrack(GhosttyTrackedGridRef *ref) {
    if (*ref) ghostty_tracked_grid_ref_free(*ref);
    *ref = NULL;
}

// Failed commands are badged on their command line, which a tracked reference follows through scrolling and reflow.
static void on_semantic_prompt(GhosttyTerminal terminal, void *userdata, const GhosttyTerminalSemanticPrompt *event) {
    gav_vt *vt = userdata;
    switch (event->kind) {
        case GHOSTTY_SEMANTIC_PROMPT_INPUT_START: {
            uint16_t row = 0;
            untrack(&vt->input_line);
            ghostty_terminal_get(terminal, GHOSTTY_TERMINAL_DATA_CURSOR_Y, &row);
            GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_ACTIVE, .value = { .coordinate = { .x = 0, .y = row } } };
            if (ghostty_terminal_grid_ref_track(terminal, point, &vt->input_line) != GHOSTTY_SUCCESS) vt->input_line = NULL;
            break;
        }
        case GHOSTTY_SEMANTIC_PROMPT_OUTPUT_START:
            untrack(&vt->running_line);
            vt->running_line = vt->input_line;
            vt->input_line = NULL;
            break;
        case GHOSTTY_SEMANTIC_PROMPT_COMMAND_END:
            if (vt->running_line && event->has_exit_code && event->exit_code != 0) {
                if (vt->failed_count == GAV_FAILED_COMMANDS) {
                    untrack(&vt->failed[0]);
                    memmove(vt->failed, vt->failed + 1, (GAV_FAILED_COMMANDS - 1) * sizeof *vt->failed);
                    vt->failed_count--;
                }
                vt->failed[vt->failed_count++] = vt->running_line;
                vt->running_line = NULL;
            }
            untrack(&vt->running_line);
            break;
        default:
            break;
    }
}

// A command line is still on screen while its first cell keeps the prompt/input mark; a program that erases or redraws
// the row (a full-screen TUI) leaves output cells there, and the failed mark goes with the content.
static bool command_line_intact(GhosttyTrackedGridRef ref) {
    GhosttyGridRef grid = { 0 };
    GhosttyCell cell = 0;
    GhosttyCellSemanticContent content = GHOSTTY_CELL_SEMANTIC_OUTPUT;
    if (ghostty_tracked_grid_ref_snapshot(ref, &grid) != GHOSTTY_SUCCESS) return false;
    if (ghostty_grid_ref_cell(&grid, &cell) != GHOSTTY_SUCCESS) return false;
    return ghostty_cell_get(cell, GHOSTTY_CELL_DATA_SEMANTIC_CONTENT, &content) == GHOSTTY_SUCCESS && content != GHOSTTY_CELL_SEMANTIC_OUTPUT;
}

// The viewport rows that hold the command line of a command that exited non-zero. None on the alternate screen, where
// the primary screen's lines are hidden; lines that were erased or overwritten are forgotten.
GAV_API size_t gav_vt_failed_rows(gav_vt *vt, uint16_t *rows, size_t capacity) {
    GhosttyTerminalScreen screen = GHOSTTY_TERMINAL_SCREEN_PRIMARY;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN, &screen);
    if (screen != GHOSTTY_TERMINAL_SCREEN_PRIMARY) return 0;
    size_t count = 0;
    for (size_t i = 0; i < vt->failed_count;) {
        if (!command_line_intact(vt->failed[i])) {
            untrack(&vt->failed[i]);
            memmove(vt->failed + i, vt->failed + i + 1, (vt->failed_count - i - 1) * sizeof *vt->failed);
            vt->failed_count--;
            continue;
        }
        GhosttyPointCoordinate point = { 0 };
        if (count < capacity && ghostty_tracked_grid_ref_point(vt->failed[i], GHOSTTY_POINT_TAG_VIEWPORT, &point) == GHOSTTY_SUCCESS) rows[count++] = (uint16_t)point.y;
        i++;
    }
    return count;
}

GAV_API void gav_vt_free(gav_vt *vt) {
    if (!vt) return;
    untrack(&vt->input_line);
    untrack(&vt->running_line);
    for (size_t i = 0; i < vt->failed_count; i++) untrack(&vt->failed[i]);
    for (int i = 0; i < 3; i++) if (vt->gesture_events[i]) ghostty_selection_gesture_event_free(vt->gesture_events[i]);
    if (vt->gesture) ghostty_selection_gesture_free(vt->gesture, vt->terminal);
    if (vt->mouse_event) ghostty_mouse_event_free(vt->mouse_event);
    if (vt->mouse) ghostty_mouse_encoder_free(vt->mouse);
    if (vt->key) ghostty_key_event_free(vt->key);
    if (vt->keys) ghostty_key_encoder_free(vt->keys);
    if (vt->image_iterator) ghostty_render_state_image_iterator_free(vt->image_iterator);
    if (vt->row_cells) ghostty_render_state_row_cells_free(vt->row_cells);
    if (vt->rows) ghostty_render_state_row_iterator_free(vt->rows);
    if (vt->render) ghostty_render_state_free(vt->render);
    if (vt->terminal) ghostty_terminal_free(vt->terminal);
    free(vt->cells);
    free(vt->text);
    free(vt->images);
    free(vt);
}

GAV_API gav_vt *gav_vt_new(uint16_t columns, uint16_t rows, size_t scrollback_bytes, gav_vt_write_cb write, void *context) {
    gav_vt *vt = calloc(1, sizeof *vt);
    if (!vt) return NULL;
    vt->write = write;
    vt->context = context;
    vt->cell_width = vt->cell_height = 1;
    static const GhosttySelectionGestureEventType types[3] = {
        GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_PRESS, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_DRAG, GHOSTTY_SELECTION_GESTURE_EVENT_TYPE_RELEASE };
    bool ok = ghostty_terminal_new(GAV_ALLOCATOR, &vt->terminal, columns, rows) == GHOSTTY_SUCCESS &&
        ghostty_render_state_new(GAV_ALLOCATOR, &vt->render) == GHOSTTY_SUCCESS &&
        ghostty_render_state_row_iterator_new(GAV_ALLOCATOR, &vt->rows) == GHOSTTY_SUCCESS &&
        ghostty_render_state_row_cells_new(GAV_ALLOCATOR, &vt->row_cells) == GHOSTTY_SUCCESS &&
        ghostty_key_encoder_new(GAV_ALLOCATOR, &vt->keys) == GHOSTTY_SUCCESS &&
        ghostty_key_event_new(GAV_ALLOCATOR, &vt->key) == GHOSTTY_SUCCESS &&
        ghostty_mouse_encoder_new(GAV_ALLOCATOR, &vt->mouse) == GHOSTTY_SUCCESS &&
        ghostty_mouse_event_new(GAV_ALLOCATOR, &vt->mouse_event) == GHOSTTY_SUCCESS &&
        ghostty_render_state_image_iterator_new(GAV_ALLOCATOR, &vt->image_iterator) == GHOSTTY_SUCCESS &&
        ghostty_selection_gesture_new(GAV_ALLOCATOR, &vt->gesture) == GHOSTTY_SUCCESS;
    for (int i = 0; ok && i < 3; i++) ok = ghostty_selection_gesture_event_new(GAV_ALLOCATOR, &vt->gesture_events[i], types[i]) == GHOSTTY_SUCCESS;
    if (!ok) { gav_vt_free(vt); return NULL; }
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_USERDATA, vt);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_WRITE_PTY, (const void *)write_pty);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SEMANTIC_PROMPT, (const void *)on_semantic_prompt);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SIZE, (const void *)report_size);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_XTVERSION, (const void *)report_xtversion);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_DEVICE_ATTRIBUTES, (const void *)report_attributes);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_COLOR_SCHEME, (const void *)report_color_scheme);
    // The TERM the host gives every shell (PtyTerminalService); XTGETTCAP TN must agree with it.
    GhosttyString name = { (const uint8_t *)"xterm-256color", 14 };
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_TERMINFO_NAME, &name);
#ifdef __APPLE__
    gav_vt_install_clipboard(vt->terminal);
#endif
    GhosttyTerminalModeConfig graphemes = { .mode = GHOSTTY_MODE_GRAPHEME_CLUSTER, .value = true };
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_MODE_DEFAULT, &graphemes);
    // History is kept in whole pages of about 400 KB, so the limit is met within one page.
    size_t bytes = scrollback_bytes;
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_BYTES, &bytes);
    return vt;
}

static void copy_clipboard(GhosttyTerminal terminal, void *userdata, const GhosttyClipboardWrite *request) {
    (void)terminal;
    gav_vt *vt = userdata;
    GhosttyClipboardWriteReply reply = { .size = sizeof(reply), .result = GHOSTTY_CLIPBOARD_WRITE_RESULT_UNSUPPORTED };
    if (request->contents_len == 0) {
        vt->copy(vt->context, NULL, 0);
        reply.result = GHOSTTY_CLIPBOARD_WRITE_RESULT_SUCCESS;
    }
    for (size_t i = 0; i < request->contents_len; i++) {
        GhosttyClipboardContent content = request->contents[i];
        if (content.mime.len != 10 || memcmp(content.mime.ptr, "text/plain", 10)) continue;
        vt->copy(vt->context, content.data.ptr, content.data.len);
        reply.result = GHOSTTY_CLIPBOARD_WRITE_RESULT_SUCCESS;
        break;
    }
    request->reply(request, &reply);
}

// Hands OSC 52 text to the caller's clipboard where the native bridge has none; an empty write clears it.
// Clipboard reads stay unanswered there, since they must reply before an asynchronous clipboard can.
GAV_API void gav_vt_set_clipboard_write(gav_vt *vt, gav_vt_write_cb copy) {
    vt->copy = copy;
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_CLIPBOARD_WRITE, (const void *)copy_clipboard);
}

GAV_API void gav_vt_write(gav_vt *vt, const uint8_t *data, size_t len) { ghostty_terminal_vt_write(vt->terminal, data, len); }

GAV_API void gav_vt_resize(gav_vt *vt, uint16_t columns, uint16_t rows, uint32_t cell_width, uint32_t cell_height) {
    vt->cell_width = cell_width ? cell_width : 1;
    vt->cell_height = cell_height ? cell_height : 1;
    ghostty_terminal_resize(vt->terminal, columns, rows, vt->cell_width, vt->cell_height);
    GhosttyMouseEncoderSize size = GHOSTTY_INIT_SIZED(GhosttyMouseEncoderSize);
    size.screen_width = columns * vt->cell_width;
    size.screen_height = rows * vt->cell_height;
    size.cell_width = vt->cell_width;
    size.cell_height = vt->cell_height;
    ghostty_mouse_encoder_set(vt->mouse, GHOSTTY_MOUSE_ENCODER_OPT_SIZE, &size);
}

// colors: background, foreground, cursor (zero alpha: unset), then the 16 ANSI colors.
GAV_API void gav_vt_set_colors(gav_vt *vt, const uint32_t *colors) {
    GhosttyColorRgb background = rgb(colors[0]), foreground = rgb(colors[1]), cursor = rgb(colors[2]);
    vt->light_background = (background.r * 299 + background.g * 587 + background.b * 114) / 1000 >= 128;
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_COLOR_BACKGROUND, &background);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_COLOR_FOREGROUND, &foreground);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_COLOR_CURSOR, colors[2] >> 24 ? &cursor : NULL);
    GhosttyColorRgb palette[256];
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_COLOR_PALETTE_DEFAULT, palette);
    for (int i = 0; i < 16; i++) palette[i] = rgb(colors[3 + i]);
    ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_COLOR_PALETTE, palette);
}

GAV_API void gav_vt_set_option_as_alt(gav_vt *vt, bool value) { vt->option_as_alt = value; }

static bool mode(gav_vt *vt, GhosttyMode which) {
    GhosttyTerminalModeConfig config = { .mode = which };
    return ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_MODE, &config) == GHOSTTY_SUCCESS && config.value;
}

static bool reserve(void **buffer, size_t *capacity, size_t count, size_t size) {
    if (count <= *capacity) return true;
    size_t next = *capacity ? *capacity : 256;
    while (next < count) next *= 2;
    void *grown = realloc(*buffer, next * size);
    if (!grown) return false;
    *buffer = grown;
    *capacity = next;
    return true;
}

// Captures the viewport. The returned buffers stay valid until the next snapshot or gav_vt_free.
GAV_API bool gav_vt_snapshot(gav_vt *vt, gav_vt_frame *frame) {
    memset(frame, 0, sizeof *frame);
    if (ghostty_render_state_update(vt->render, vt->terminal) != GHOSTTY_SUCCESS) return false;
    GhosttyRenderStateDirty dirty = GHOSTTY_RENDER_STATE_DIRTY_FALSE;
    ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_DIRTY, &dirty);
    ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_COLS, &frame->columns);
    ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_ROWS, &frame->rows);
    GhosttyRenderStateColors colors = GHOSTTY_INIT_SIZED(GhosttyRenderStateColors);
    ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_COLORS, &colors);
    frame->background = argb(colors.background);
    frame->foreground = argb(colors.foreground);
    frame->cursor_color = colors.cursor_has_value ? argb(colors.cursor) : 0;
    GhosttyRenderStateCursor cursor = GHOSTTY_INIT_SIZED(GhosttyRenderStateCursor);
    ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_CURSOR, &cursor);
    frame->cursor_visible = cursor.visible && cursor.viewport_has_value;
    if (frame->cursor_visible) {
        frame->cursor_x = cursor.viewport_x;
        frame->cursor_y = cursor.viewport_y;
        frame->cursor_wide_tail = cursor.wide_tail;
    }
    frame->cursor_blinking = cursor.blinking;
    frame->cursor_style = (uint8_t)cursor.visual_style;
    frame->dirty = (uint8_t)dirty;
    GhosttyTerminalScreen screen = GHOSTTY_TERMINAL_SCREEN_PRIMARY;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN, &screen);
    frame->alternate_screen = screen == GHOSTTY_TERMINAL_SCREEN_ALTERNATE;
    bool tracking = false;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING, &tracking);
    frame->mouse_tracking = tracking;
    GhosttyTerminalScrollbar scrollbar = { 0 };
    if (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &scrollbar) == GHOSTTY_SUCCESS) {
        frame->scroll_total = scrollbar.total;
        frame->scroll_offset = scrollbar.offset;
        frame->scroll_length = scrollbar.len;
    }

    size_t count = (size_t)frame->columns * frame->rows;
    if (!reserve((void **)&vt->cells, &vt->cell_capacity, count ? count : 1, sizeof *vt->cells)) return false;
    memset(vt->cells, 0, count * sizeof *vt->cells);
    size_t used = 0;
    if (ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_ROW_ITERATOR, &vt->rows) != GHOSTTY_SUCCESS) return false;
    for (uint16_t y = 0; y < frame->rows && ghostty_render_state_row_iterator_next(vt->rows); y++) {
        GhosttyRow raw_row = 0;
        bool wrapped = false;
        ghostty_render_state_row_get(vt->rows, GHOSTTY_RENDER_STATE_ROW_DATA_RAW, &raw_row);
        ghostty_row_get(raw_row, GHOSTTY_ROW_DATA_WRAP, &wrapped);
        vt->cells[(size_t)y * frame->columns].row_wrapped = wrapped ? 1 : 0;
        GhosttyRenderStateRowSelection selection = GHOSTTY_INIT_SIZED(GhosttyRenderStateRowSelection);
        bool selected = ghostty_render_state_row_get(vt->rows, GHOSTTY_RENDER_STATE_ROW_DATA_SELECTION, &selection) == GHOSTTY_SUCCESS;
        if (ghostty_render_state_row_get(vt->rows, GHOSTTY_RENDER_STATE_ROW_DATA_CELLS, &vt->row_cells) != GHOSTTY_SUCCESS) continue;
        for (uint16_t x = 0; x < frame->columns && ghostty_render_state_row_cells_next(vt->row_cells); x++) {
            gav_vt_cell *cell = &vt->cells[(size_t)y * frame->columns + x];
            GhosttyCell raw = 0;
            ghostty_render_state_row_cells_get(vt->row_cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_RAW, &raw);
            GhosttyCellWide wide = GHOSTTY_CELL_WIDE_NARROW;
            ghostty_cell_get(raw, GHOSTTY_CELL_DATA_WIDE, &wide);
            cell->wide = (uint8_t)wide;
            bool hyperlink = false;
            ghostty_cell_get(raw, GHOSTTY_CELL_DATA_HAS_HYPERLINK, &hyperlink);
            uint32_t length = 0;
            ghostty_render_state_row_cells_get(vt->row_cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_LEN, &length);
            if (length) {
                if (!reserve((void **)&vt->text, &vt->text_capacity, used + length, sizeof *vt->text)) return false;
                GhosttyCodepointBuffer graphemes = { .ptr = vt->text + used, .cap = length };
                ghostty_render_state_row_cells_get(vt->row_cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_GRAPHEMES_BUF, &graphemes);
                cell->text = (uint32_t)used;
                cell->length = (uint16_t)length;
                used += length;
            }
            GhosttyStyle style;
            ghostty_render_state_row_cells_get(vt->row_cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_STYLE, &style);
            cell->foreground = resolve(style.fg_color, &colors);
            cell->underline_color = resolve(style.underline_color, &colors);
            // Background-only cells carry their color in the cell content rather than a style.
            GhosttyColorRgb background;
            cell->background = ghostty_render_state_row_cells_get(vt->row_cells, GHOSTTY_RENDER_STATE_ROW_CELLS_DATA_BG_COLOR, &background) == GHOSTTY_SUCCESS
                ? argb(background) : 0;
            cell->underline = (uint8_t)GHOSTTY_STYLE_UNDERLINE(style);
            cell->flags = ((style.flags & GHOSTTY_STYLE_FLAG_BOLD) ? GAV_CELL_BOLD : 0) | ((style.flags & GHOSTTY_STYLE_FLAG_ITALIC) ? GAV_CELL_ITALIC : 0) |
                ((style.flags & GHOSTTY_STYLE_FLAG_FAINT) ? GAV_CELL_FAINT : 0) | ((style.flags & GHOSTTY_STYLE_FLAG_BLINK) ? GAV_CELL_BLINK : 0) |
                ((style.flags & GHOSTTY_STYLE_FLAG_INVERSE) ? GAV_CELL_INVERSE : 0) | ((style.flags & GHOSTTY_STYLE_FLAG_INVISIBLE) ? GAV_CELL_INVISIBLE : 0) |
                ((style.flags & GHOSTTY_STYLE_FLAG_STRIKETHROUGH) ? GAV_CELL_STRIKETHROUGH : 0) | ((style.flags & GHOSTTY_STYLE_FLAG_OVERLINE) ? GAV_CELL_OVERLINE : 0) |
                (selected && x >= selection.start_x && x <= selection.end_x ? GAV_CELL_SELECTED : 0) |
                (hyperlink ? GAV_CELL_HYPERLINK : 0);
        }
        bool clean = false;
        ghostty_render_state_row_set(vt->rows, GHOSTTY_RENDER_STATE_ROW_OPT_DIRTY, &clean);
    }
    frame->cells = vt->cells;
    frame->text = vt->text;
    size_t images = 0;
    if (ghostty_render_state_get(vt->render, GHOSTTY_RENDER_STATE_DATA_IMAGE_ITERATOR, &vt->image_iterator) == GHOSTTY_SUCCESS) {
        while (ghostty_render_state_image_iterator_next(vt->image_iterator)) {
            GhosttyImageProtocol protocol = GHOSTTY_IMAGE_PROTOCOL_KITTY;
            ghostty_render_state_image_get(vt->image_iterator, GHOSTTY_RENDER_STATE_IMAGE_DATA_PROTOCOL, &protocol);
            if (protocol != GHOSTTY_IMAGE_PROTOCOL_KITTY) continue;
            if (!reserve((void **)&vt->images, &vt->image_capacity, images + 1, sizeof *vt->images)) return false;
            gav_vt_image *image = &vt->images[images];
            GhosttyImageLayer layer = GHOSTTY_IMAGE_LAYER_ABOVE_TEXT;
            const GhosttyRenderStateImageData keys[] = {
                GHOSTTY_RENDER_STATE_IMAGE_DATA_IMAGE_ID, GHOSTTY_RENDER_STATE_IMAGE_DATA_IMAGE_GENERATION,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_LAYER, GHOSTTY_RENDER_STATE_IMAGE_DATA_VIEWPORT_COL,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_VIEWPORT_ROW, GHOSTTY_RENDER_STATE_IMAGE_DATA_CELL_OFFSET_X,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_CELL_OFFSET_Y, GHOSTTY_RENDER_STATE_IMAGE_DATA_PIXEL_WIDTH,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_PIXEL_HEIGHT, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_X,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_Y, GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_WIDTH,
                GHOSTTY_RENDER_STATE_IMAGE_DATA_SOURCE_HEIGHT };
            void *values[] = { &image->id, &image->generation, &layer, &image->column, &image->row, &image->offset_x, &image->offset_y,
                &image->width, &image->height, &image->source_x, &image->source_y, &image->source_width, &image->source_height };
            if (ghostty_render_state_image_get_multi(vt->image_iterator, sizeof keys / sizeof *keys, keys, values, NULL) != GHOSTTY_SUCCESS) continue;
            image->layer = (int32_t)layer;
            images++;
        }
    }
    frame->images = vt->images;
    frame->image_count = images;
    GhosttyRenderStateDirty clean = GHOSTTY_RENDER_STATE_DIRTY_FALSE;
    ghostty_render_state_set(vt->render, GHOSTTY_RENDER_STATE_OPT_DIRTY, &clean);
    return true;
}

// Each encoder writes at most capacity bytes and returns the encoded length, 0 when nothing is sent.
GAV_API size_t gav_vt_key(gav_vt *vt, int32_t action, int32_t key, uint16_t mods, uint16_t consumed_mods,
                          const char *text, uint32_t unshifted, char *out, size_t capacity) {
    ghostty_key_encoder_set_from_terminal(vt->keys, vt->terminal);
    GhosttyOptionAsAlt alt = vt->option_as_alt ? GHOSTTY_OPTION_AS_ALT_TRUE : GHOSTTY_OPTION_AS_ALT_FALSE;
    ghostty_key_encoder_set(vt->keys, GHOSTTY_KEY_ENCODER_OPT_MACOS_OPTION_AS_ALT, &alt);
    ghostty_key_event_set_action(vt->key, (GhosttyKeyAction)action);
    ghostty_key_event_set_key(vt->key, (GhosttyKey)key);
    ghostty_key_event_set_mods(vt->key, mods);
    ghostty_key_event_set_consumed_mods(vt->key, consumed_mods);
    ghostty_key_event_set_utf8(vt->key, (GhosttyString){ .ptr = (const uint8_t *)text, .len = text ? strlen(text) : 0 });
    ghostty_key_event_set_unshifted_codepoint(vt->key, unshifted);
    size_t written = 0;
    return ghostty_key_encoder_encode(vt->keys, vt->key, (uint8_t *)out, capacity, &written) == GHOSTTY_SUCCESS ? written : 0;
}

// Returns false when the terminal does not track the mouse, so the caller handles the gesture itself.
GAV_API bool gav_vt_mouse(gav_vt *vt, int32_t action, int32_t button, uint16_t mods, float x, float y,
                          char *out, size_t capacity, size_t *written) {
    *written = 0;
    bool tracking = false;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_MOUSE_TRACKING, &tracking);
    if (!tracking) return false;
    ghostty_mouse_encoder_set_from_terminal(vt->mouse, vt->terminal);
    ghostty_mouse_event_set_action(vt->mouse_event, (GhosttyMouseAction)action);
    if (button) ghostty_mouse_event_set_button(vt->mouse_event, (GhosttyMouseButton)button);
    else ghostty_mouse_event_clear_button(vt->mouse_event);
    ghostty_mouse_event_set_mods(vt->mouse_event, mods);
    ghostty_mouse_event_set_position(vt->mouse_event, (GhosttyMousePosition){ .x = x, .y = y });
    if (ghostty_mouse_encoder_encode(vt->mouse, vt->mouse_event, (uint8_t *)out, capacity, written) != GHOSTTY_SUCCESS) *written = 0;
    return true;
}

GAV_API size_t gav_vt_paste(gav_vt *vt, const char *text, size_t len, char *out, size_t capacity) {
    char *copy = malloc(len ? len : 1);
    if (!copy) return 0;
    memcpy(copy, text, len);
    size_t written = 0;
    GhosttyResult result = ghostty_paste_encode(copy, len, mode(vt, GHOSTTY_MODE_BRACKETED_PASTE), (uint8_t *)out, capacity, &written);
    free(copy);
    return result == GHOSTTY_SUCCESS ? written : 0;
}

GAV_API size_t gav_vt_focus(gav_vt *vt, bool gained, char *out, size_t capacity) {
    if (!mode(vt, GHOSTTY_MODE_FOCUS_EVENT)) return 0;
    size_t written = 0;
    return ghostty_focus_encode(gained ? GHOSTTY_FOCUS_GAINED : GHOSTTY_FOCUS_LOST, (uint8_t *)out, capacity, &written) == GHOSTTY_SUCCESS ? written : 0;
}

// delta rows: negative scrolls back into history; zero returns to the bottom.
GAV_API void gav_vt_scroll(gav_vt *vt, int64_t delta) {
    GhosttyTerminalScrollViewport scroll = { .tag = delta ? GHOSTTY_TERMINAL_SCROLL_VIEWPORT_DELTA : GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM };
    scroll.value.delta = (intptr_t)delta;
    ghostty_terminal_scroll_viewport(vt->terminal, scroll);
}

enum { GAV_SELECT_EXTEND = 1, GAV_SELECT_RECTANGLE = 2 };

// kind: 0 press, 1 drag, 2 release, at a pixel position inside the grid. A press that asks to extend drags the selection
// there from where the last press put its anchor, as Ghostty's Shift-click does, and returns true.
GAV_API bool gav_vt_select(gav_vt *vt, int32_t kind, double x, double y, uint64_t time_ns, int32_t flags) {
    uint16_t columns = 0, rows = 0;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_COLS, &columns);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ROWS, &rows);
    if (!columns || !rows) return false;
    // Repeat clicks within half a second and a cell of the last one count, as Ghostty's default click-repeat-interval does.
    uint64_t interval = 500000000ull;
    bool extend = false;
    if (kind == 0) {
        GhosttySelection current = { 0 };
        // A quicker second click still counts toward a double click instead.
        extend = (flags & GAV_SELECT_EXTEND) && vt->pressed_ns && time_ns - vt->pressed_ns > interval &&
            ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SELECTION, &current) == GHOSTTY_SUCCESS;
        if (extend) kind = 1;
        else vt->pressed_ns = time_ns;
    }
    double column = x / vt->cell_width, row = y / vt->cell_height;
    GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = {
        .x = (uint16_t)(column < 0 ? 0 : column >= columns ? columns - 1 : column),
        .y = (uint32_t)(row < 0 ? 0 : row >= rows ? rows - 1 : row) } } };
    GhosttyGridRef ref = { 0 };
    if (ghostty_terminal_grid_ref(vt->terminal, point, &ref) != GHOSTTY_SUCCESS) return false;
    GhosttySelectionGestureEvent event = vt->gesture_events[kind];
    GhosttySurfacePosition position = { .x = x, .y = y };
    GhosttySelectionGestureGeometry geometry = { .columns = columns, .cell_width = vt->cell_width, .screen_height = rows * vt->cell_height };
    ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REF, &ref);
    ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_POSITION, &position);
    ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_GEOMETRY, &geometry);
    ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_TIME_NS, &time_ns);
    // Ghostty's Cmd/Ctrl+triple-click selects the command output under the pointer instead of the line.
    GhosttySelectionGestureBehaviors behaviors = { GHOSTTY_SELECTION_GESTURE_BEHAVIOR_CELL, GHOSTTY_SELECTION_GESTURE_BEHAVIOR_WORD,
        vt->triple_output ? GHOSTTY_SELECTION_GESTURE_BEHAVIOR_OUTPUT : GHOSTTY_SELECTION_GESTURE_BEHAVIOR_LINE };
    double distance = vt->cell_width;
    if (kind == 0) {
        ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_BEHAVIORS, &behaviors);
        ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_INTERVAL_NS, &interval);
        ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_REPEAT_DISTANCE, &distance);
    }
    if (kind == 1) {
        bool rectangle = (flags & GAV_SELECT_RECTANGLE) != 0;
        ghostty_selection_gesture_event_set(event, GHOSTTY_SELECTION_GESTURE_EVENT_OPT_RECTANGLE, &rectangle);
    }
    GhosttySelection selection = { 0 };
    GhosttyResult result = ghostty_selection_gesture_event(vt->gesture, vt->terminal, event, &selection);
    if (result == GHOSTTY_SUCCESS) ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SELECTION, &selection);
    else if (kind == 0) ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SELECTION, NULL);
    return extend;
}

// Rows in screen coordinates: 0 is the oldest scrollback row; the scrollbar's offset is the viewport's top row.
static bool screen_row(gav_vt *vt, uint64_t y, GhosttyRow *row) {
    GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_SCREEN, .value = { .coordinate = { .x = 0, .y = (uint32_t)y } } };
    GhosttyGridRef ref = { 0 };
    return ghostty_terminal_grid_ref(vt->terminal, point, &ref) == GHOSTTY_SUCCESS && ghostty_grid_ref_row(&ref, row) == GHOSTTY_SUCCESS;
}

static GhosttyRowSemanticPrompt row_prompt(GhosttyRow row) {
    GhosttyRowSemanticPrompt prompt = GHOSTTY_ROW_SEMANTIC_NONE;
    ghostty_row_get(row, GHOSTTY_ROW_DATA_SEMANTIC_PROMPT, &prompt);
    return prompt;
}

// Ghostty's jump_to_prompt (PageList.scrollPrompt): the viewport's top moves to the delta-th prompt above or below it,
// skipping the prompt it shows; a prompt in the active area returns to the bottom. False when there is none.
GAV_API bool gav_vt_jump_to_prompt(gav_vt *vt, int32_t delta) {
    if (!delta) return false;
    GhosttyTerminalScrollbar bar = { 0 };
    if (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &bar) != GHOSTTY_SUCCESS || !bar.total) return false;
    int64_t y = (int64_t)bar.offset + (delta < 0 ? -1 : 1);
    GhosttyRow row;
    if (delta > 0 && screen_row(vt, bar.offset, &row) && row_prompt(row) != GHOSTTY_ROW_SEMANTIC_NONE)
        while (y < (int64_t)bar.total && screen_row(vt, (uint64_t)y, &row) && row_prompt(row) == GHOSTTY_ROW_SEMANTIC_PROMPT_CONTINUATION) y++;
    int32_t remaining = delta < 0 ? -delta : delta;
    int64_t found = -1;
    for (; y >= 0 && y < (int64_t)bar.total; y += delta < 0 ? -1 : 1) {
        if (!screen_row(vt, (uint64_t)y, &row) || row_prompt(row) != GHOSTTY_ROW_SEMANTIC_PROMPT) continue;
        found = y;
        if (--remaining == 0) break;
    }
    if (found < 0) return false;
    GhosttyTerminalScrollViewport scroll = { .tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_ROW };
    if ((uint64_t)found + bar.len >= bar.total) scroll.tag = GHOSTTY_TERMINAL_SCROLL_VIEWPORT_BOTTOM;
    else scroll.value.row = (size_t)found;
    ghostty_terminal_scroll_viewport(vt->terminal, scroll);
    return true;
}

// The OSC 8 URI of a viewport cell; returns its length, which may exceed capacity, and 0 without one.
GAV_API size_t gav_vt_hyperlink(gav_vt *vt, uint16_t x, uint16_t y, uint8_t *out, size_t capacity) {
    GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = x, .y = y } } };
    GhosttyGridRef ref = { 0 };
    if (ghostty_terminal_grid_ref(vt->terminal, point, &ref) != GHOSTTY_SUCCESS) return 0;
    size_t length = 0;
    GhosttyResult result = ghostty_grid_ref_hyperlink_uri(&ref, out, capacity, &length);
    return result == GHOSTTY_SUCCESS || result == GHOSTTY_OUT_OF_SPACE ? length : 0;
}

// The pointer shape the program asked for with OSC 22, as GhosttyMouseShape.
GAV_API int32_t gav_vt_mouse_shape(gav_vt *vt) {
    GhosttyMouseShape shape = GHOSTTY_MOUSE_SHAPE_TEXT;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_MOUSE_SHAPE, &shape);
    return (int32_t)shape;
}

GAV_API void gav_vt_select_all(gav_vt *vt) {
    GhosttySelection selection = { 0 };
    if (ghostty_terminal_select_all(vt->terminal, &selection) == GHOSTTY_SUCCESS)
        ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SELECTION, &selection);
}

GAV_API void gav_vt_clear_selection(gav_vt *vt) { ghostty_terminal_set(vt->terminal, GHOSTTY_TERMINAL_OPT_SELECTION, NULL); }

static size_t format(gav_vt *vt, const GhosttySelection *selection, char *out, size_t capacity) {
    GhosttyFormatter formatter;
    // The default allocator grows WebAssembly memory itself, under the Emscripten heap's feet.
    if (ghostty_formatter_terminal_new(GAV_ALLOCATOR, &formatter, vt->terminal) != GHOSTTY_SUCCESS) return 0;
    bool yes = true;
    ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_UNWRAP, &yes);
    ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_TRIM, &yes);
    ghostty_formatter_set(formatter, GHOSTTY_FORMATTER_OPT_SELECTION, selection);
    size_t written = 0;
    GhosttyResult result = ghostty_formatter_format_buf(formatter, (uint8_t *)out, capacity, &written);
    ghostty_formatter_free(formatter);
    return result == GHOSTTY_SUCCESS || result == GHOSTTY_OUT_OF_SPACE ? written : 0;
}

GAV_API void gav_vt_set_triple_output(gav_vt *vt, bool value) { vt->triple_output = value; }

static bool viewport_ref(gav_vt *vt, double x, double y, GhosttyGridRef *ref) {
    uint16_t columns = 0, rows = 0;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_COLS, &columns);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ROWS, &rows);
    double column = x / vt->cell_width, row = y / vt->cell_height;
    if (!columns || !rows || column < 0 || row < 0 || column >= columns || row >= rows) return false;
    GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_VIEWPORT, .value = { .coordinate = { .x = (uint16_t)column, .y = (uint32_t)row } } };
    return ghostty_terminal_grid_ref(vt->terminal, point, ref) == GHOSTTY_SUCCESS;
}

// The command output at a grid pixel, as Ghostty's Cmd/Ctrl+triple-click selects it. Returns the text's length, which
// may exceed capacity, or -1 when the point is not in a command's output.
GAV_API int64_t gav_vt_command_output(gav_vt *vt, double x, double y, char *out, size_t capacity) {
    GhosttyGridRef ref = { 0 };
    GhosttySelection selection = { 0 };
    if (!viewport_ref(vt, x, y, &ref) || ghostty_terminal_select_output(vt->terminal, &ref, &selection) != GHOSTTY_SUCCESS) return -1;
    return (int64_t)format(vt, &selection, out, capacity);
}

static bool screen_ref(gav_vt *vt, uint16_t x, uint64_t y, GhosttyGridRef *ref) {
    GhosttyPoint point = { .tag = GHOSTTY_POINT_TAG_SCREEN, .value = { .coordinate = { .x = x, .y = (uint32_t)y } } };
    return ghostty_terminal_grid_ref(vt->terminal, point, ref) == GHOSTTY_SUCCESS;
}

static bool input_cell(gav_vt *vt, uint16_t x, uint64_t y) {
    GhosttyGridRef ref = { 0 };
    GhosttyCell cell = 0;
    GhosttyCellSemanticContent content = GHOSTTY_CELL_SEMANTIC_OUTPUT;
    return screen_ref(vt, x, y, &ref) && ghostty_grid_ref_cell(&ref, &cell) == GHOSTTY_SUCCESS &&
        ghostty_cell_get(cell, GHOSTTY_CELL_DATA_SEMANTIC_CONTENT, &content) == GHOSTTY_SUCCESS && content == GHOSTTY_CELL_SEMANTIC_INPUT;
}

static bool row_flag(gav_vt *vt, uint64_t y, GhosttyRowData data) {
    GhosttyRow row;
    bool value = false;
    return screen_row(vt, y, &row) && ghostty_row_get(row, data, &value) == GHOSTTY_SUCCESS && value;
}

// Ghostty's cursor-click-to-move (Surface.maybePromptClick with the line mode, Screen.promptClickLine): a click on the
// input line while the shell waits at its prompt (OSC 133 B before C) becomes the left or right arrows that move the
// shell's cursor there, counting only input cells across soft wraps. Writes the keys and returns their length; 0 off the
// primary screen, away from a prompt, with a selection, or above the prompt.
GAV_API size_t gav_vt_prompt_click(gav_vt *vt, double px, double py, char *out, size_t capacity) {
    GhosttyTerminalScreen screen = GHOSTTY_TERMINAL_SCREEN_PRIMARY;
    bool at_prompt = false;
    GhosttySelection existing = { 0 };
    GhosttyTerminalScrollbar bar = { 0 };
    uint16_t columns = 0, rows = 0, cursor_x = 0, cursor_row = 0;
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ACTIVE_SCREEN, &screen);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_CURSOR_AT_PROMPT, &at_prompt);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_COLS, &columns);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_ROWS, &rows);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_CURSOR_X, &cursor_x);
    ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_CURSOR_Y, &cursor_row);
    if (screen != GHOSTTY_TERMINAL_SCREEN_PRIMARY || !at_prompt || !columns || !rows ||
        // A single click leaves an empty selection where it pressed; only a selection with text completes a drag instead.
        (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SELECTION, &existing) == GHOSTTY_SUCCESS && format(vt, &existing, NULL, 0) > 0) ||
        ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SCROLLBAR, &bar) != GHOSTTY_SUCCESS || bar.total < rows) return 0;
    double column = px / vt->cell_width, row = py / vt->cell_height;
    if (column < 0 || row < 0 || column >= columns || row >= rows) return 0;
    uint16_t click_x = (uint16_t)column;
    uint64_t click_y = bar.offset + (uint64_t)row, cursor_y = bar.total - rows + cursor_row;
    // The click must be at or below the prompt the cursor is in.
    int64_t prompt = (int64_t)cursor_y;
    GhosttyRow line;
    while (prompt >= 0 && !(screen_row(vt, (uint64_t)prompt, &line) && row_prompt(line) == GHOSTTY_ROW_SEMANTIC_PROMPT)) prompt--;
    if (prompt < 0 || click_y < (uint64_t)prompt || (click_y == cursor_y && click_x == cursor_x)) return 0;
    size_t count = 0;
    bool right = click_y > cursor_y || (click_y == cursor_y && click_x > cursor_x);
    if (right) {
        bool reached = false;
        for (uint64_t y = cursor_y; y <= click_y && !reached; y++) {
            if (y != cursor_y && !(screen_row(vt, y, &line) && row_prompt(line) == GHOSTTY_ROW_SEMANTIC_PROMPT_CONTINUATION) &&
                !row_flag(vt, y, GHOSTTY_ROW_DATA_WRAP_CONTINUATION)) break;
            uint16_t start = y == cursor_y ? cursor_x + 1 : 0;
            for (uint16_t x = start; x < columns; x++) {
                if (!input_cell(vt, x, y)) continue;
                count++;
                if (y == click_y && x == click_x) { reached = true; break; }
            }
            if (!reached && !row_flag(vt, y, GHOSTTY_ROW_DATA_WRAP)) {
                // Past the end of the input: one more step reaches the empty cell after it, as an editor would.
                if (input_cell(vt, cursor_x, cursor_y)) count++;
                break;
            }
        }
    } else {
        bool reached = false;
        for (int64_t y = (int64_t)cursor_y; y >= (int64_t)click_y && !reached; y--) {
            uint16_t end = (uint64_t)y == cursor_y ? cursor_x : columns;
            for (int x = (int)end - 1; x >= 0; x--) {
                if (!input_cell(vt, (uint16_t)x, (uint64_t)y)) continue;
                count++;
                if ((uint64_t)y == click_y && x == click_x) { reached = true; break; }
            }
            if (!row_flag(vt, (uint64_t)y, GHOSTTY_ROW_DATA_WRAP_CONTINUATION)) break;
        }
    }
    const char *arrow = mode(vt, GHOSTTY_MODE_CURSOR_KEYS) ? (right ? "\x1bOC" : "\x1bOD") : (right ? "\x1b[C" : "\x1b[D");
    size_t written = 0;
    for (size_t i = 0; i < count && written + 3 <= capacity; i++, written += 3) memcpy(out + written, arrow, 3);
    return written;
}

// Returns the length of the selected text, which may exceed capacity; 0 without a selection.
GAV_API size_t gav_vt_selection_text(gav_vt *vt, char *out, size_t capacity) {
    GhosttySelection selection = { 0 };
    if (ghostty_terminal_get(vt->terminal, GHOSTTY_TERMINAL_DATA_SELECTION, &selection) != GHOSTTY_SUCCESS) return 0;
    return format(vt, &selection, out, capacity);
}

// The whole screen and scrollback as plain text, for accessibility and checks.
GAV_API size_t gav_vt_screen_text(gav_vt *vt, char *out, size_t capacity) {
    GhosttySelection selection = { 0 };
    if (ghostty_terminal_select_all(vt->terminal, &selection) != GHOSTTY_SUCCESS) return 0;
    return format(vt, &selection, out, capacity);
}

#ifdef __EMSCRIPTEN__
// The browser links Skia's C ABI into the same WASM module; see the Skia rendering design in README.md.
extern void sk_paint_set_color(void *paint, uint32_t color);
extern void sk_canvas_draw_text_blob(void *canvas, const void *blob, float x, float y, const void *paint);
typedef struct { float left, top, right, bottom; } gav_sk_rect;
extern void sk_canvas_draw_rect(void *canvas, const gav_sk_rect *rect, const void *paint);
typedef struct {
    float left, top, cell_width, cell_height, baseline, width, height;
    int row;
} gav_row_metrics;

static uint32_t row_color(const gav_vt_frame *frame, const gav_vt_cell *cell, bool background) {
    bool inverse = (cell->flags & GAV_CELL_INVERSE) != 0;
    uint32_t value = background != inverse ? cell->background : cell->foreground;
    if (!(value >> 24)) value = background != inverse ? frame->background : frame->foreground;
    if (!background && (cell->flags & GAV_CELL_FAINT)) value = (value & 0xFFFFFFu) | 0x80000000u;
    return value;
}

GAV_API int gav_draw_ascii_row(void *canvas, void *fill, void *text, const gav_vt_frame *frame,
        const void *const *blobs, const gav_row_metrics *m) {
    const gav_vt_cell *cells = frame->cells + m->row * frame->columns;
    const uint16_t allowed = GAV_CELL_BOLD | GAV_CELL_ITALIC | GAV_CELL_FAINT | GAV_CELL_BLINK |
        GAV_CELL_INVERSE | GAV_CELL_INVISIBLE | GAV_CELL_HYPERLINK;
    for (int x = 0; x < frame->columns; x++) {
        const gav_vt_cell *cell = cells + x;
        if (cell->wide || cell->underline || (cell->flags & ~allowed) || cell->length > 1 ||
                (cell->length == 1 && (frame->text[cell->text] < 32 || frame->text[cell->text] > 126))) return 0;
    }
    const float top = m->top + m->row * m->cell_height;
    for (int x = 0; x < frame->columns;) {
        const uint32_t color = row_color(frame, cells + x, true);
        int end = x + 1;
        while (end < frame->columns && row_color(frame, cells + end, true) == color) end++;
        if (color != frame->background) {
            gav_sk_rect rect = { x == 0 ? 0 : m->left + x * m->cell_width, m->row == 0 ? 0 : top,
                end == frame->columns ? m->width : m->left + end * m->cell_width,
                m->row == frame->rows - 1 ? m->height : top + m->cell_height };
            sk_paint_set_color(fill, color);
            sk_canvas_draw_rect(canvas, &rect, fill);
        }
        x = end;
    }
    for (int x = 0; x < frame->columns; x++) {
        const gav_vt_cell *cell = cells + x;
        if (!cell->length || (cell->flags & GAV_CELL_INVISIBLE)) continue;
        const int style = ((cell->flags & GAV_CELL_BOLD) ? 1 : 0) | ((cell->flags & GAV_CELL_ITALIC) ? 2 : 0);
        const void *blob = blobs[style * 95 + frame->text[cell->text] - 32];
        if (!blob) continue;
        sk_paint_set_color(text, row_color(frame, cell, false));
        sk_canvas_draw_text_blob(canvas, blob, m->left + x * m->cell_width, top + m->baseline, text);
    }
    return 1;
}
#endif
