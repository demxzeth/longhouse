#include "longhouse/overlay.hpp"

#include "longhouse/hooks.hpp"
#include "longhouse/logger.hpp"
#include "longhouse/ue5_types.hpp"
#include "longhouse/umg_menu.hpp"

#include <Windows.h>
#include <d3d11.h>
#include <d3d11on12.h>
#include <d3d12.h>
#include <d3dcompiler.h>
#include <dxgi1_4.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <thread>
#include <vector>

namespace longhouse {

namespace {

// Top-left "Mods (Longhouse)" button geometry
constexpr float kBtnX = 24.0f;
constexpr float kBtnY = 24.0f;
constexpr float kBtnW = 196.0f;
constexpr float kBtnH = 34.0f;

constexpr float kPanelX = 24.0f;
constexpr float kPanelY = 66.0f;
constexpr float kPanelW = 480.0f;

struct Color4 {
    float r, g, b, a;
};

constexpr Color4 kColBg       = {0x1E / 255.0f, 0x1A / 255.0f, 0x16 / 255.0f, 0.93f};
constexpr Color4 kColBgHover  = {0x2E / 255.0f, 0x28 / 255.0f, 0x21 / 255.0f, 0.96f};
constexpr Color4 kColPanelBg  = {0x16 / 255.0f, 0x13 / 255.0f, 0x10 / 255.0f, 0.94f};
constexpr Color4 kColGold     = {0xC8 / 255.0f, 0xA2 / 255.0f, 0x5A / 255.0f, 1.00f};
constexpr Color4 kColText     = {0xF5 / 255.0f, 0xEC / 255.0f, 0xD7 / 255.0f, 1.00f};
constexpr Color4 kColMuted    = {0xB8 / 255.0f, 0xAD / 255.0f, 0x98 / 255.0f, 1.00f};
constexpr Color4 kColDivider  = {0xC8 / 255.0f, 0xA2 / 255.0f, 0x5A / 255.0f, 0.35f};

// Minimal 8x8 ASCII bitmap font (0x20..0x7E, 95 chars, MSB = leftmost pixel)
constexpr uint8_t kFont8x8[95][8] = {
    {0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00}, // ' '
    {0x18,0x3C,0x3C,0x18,0x18,0x00,0x18,0x00}, // '!'
    {0x36,0x36,0x00,0x00,0x00,0x00,0x00,0x00}, // '"'
    {0x36,0x36,0x7F,0x36,0x7F,0x36,0x36,0x00}, // '#'
    {0x0C,0x3E,0x03,0x1E,0x30,0x1F,0x0C,0x00}, // '$'
    {0x00,0x63,0x33,0x18,0x0C,0x66,0x63,0x00}, // '%'
    {0x1C,0x36,0x1C,0x6E,0x3B,0x33,0x6E,0x00}, // '&'
    {0x06,0x06,0x03,0x00,0x00,0x00,0x00,0x00}, // '''
    {0x18,0x0C,0x06,0x06,0x06,0x0C,0x18,0x00}, // '('
    {0x06,0x0C,0x18,0x18,0x18,0x0C,0x06,0x00}, // ')'
    {0x00,0x66,0x3C,0xFF,0x3C,0x66,0x00,0x00}, // '*'
    {0x00,0x0C,0x0C,0x3F,0x0C,0x0C,0x00,0x00}, // '+'
    {0x00,0x00,0x00,0x00,0x00,0x0C,0x0C,0x06}, // ','
    {0x00,0x00,0x00,0x3F,0x00,0x00,0x00,0x00}, // '-'
    {0x00,0x00,0x00,0x00,0x00,0x0C,0x0C,0x00}, // '.'
    {0x60,0x30,0x18,0x0C,0x06,0x03,0x01,0x00}, // '/'
    {0x3E,0x63,0x73,0x7B,0x6F,0x67,0x3E,0x00}, // '0'
    {0x0C,0x0E,0x0C,0x0C,0x0C,0x0C,0x3F,0x00}, // '1'
    {0x1E,0x33,0x30,0x1C,0x06,0x33,0x3F,0x00}, // '2'
    {0x1E,0x33,0x30,0x1C,0x30,0x33,0x1E,0x00}, // '3'
    {0x38,0x3C,0x36,0x33,0x7F,0x30,0x78,0x00}, // '4'
    {0x3F,0x03,0x1F,0x30,0x30,0x33,0x1E,0x00}, // '5'
    {0x1C,0x06,0x03,0x1F,0x33,0x33,0x1E,0x00}, // '6'
    {0x3F,0x33,0x30,0x18,0x0C,0x0C,0x0C,0x00}, // '7'
    {0x1E,0x33,0x33,0x1E,0x33,0x33,0x1E,0x00}, // '8'
    {0x1E,0x33,0x33,0x3E,0x30,0x18,0x0E,0x00}, // '9'
    {0x00,0x0C,0x0C,0x00,0x00,0x0C,0x0C,0x00}, // ':'
    {0x00,0x0C,0x0C,0x00,0x00,0x0C,0x0C,0x06}, // ';'
    {0x18,0x0C,0x06,0x03,0x06,0x0C,0x18,0x00}, // '<'
    {0x00,0x00,0x3F,0x00,0x00,0x3F,0x00,0x00}, // '='
    {0x06,0x0C,0x18,0x30,0x18,0x0C,0x06,0x00}, // '>'
    {0x1E,0x33,0x30,0x18,0x0C,0x00,0x0C,0x00}, // '?'
    {0x3E,0x63,0x7B,0x7B,0x7B,0x03,0x1E,0x00}, // '@'
    {0x0C,0x1E,0x33,0x33,0x3F,0x33,0x33,0x00}, // 'A'
    {0x3F,0x66,0x66,0x3E,0x66,0x66,0x3F,0x00}, // 'B'
    {0x3C,0x66,0x03,0x03,0x03,0x66,0x3C,0x00}, // 'C'
    {0x1F,0x36,0x66,0x66,0x66,0x36,0x1F,0x00}, // 'D'
    {0x7F,0x46,0x16,0x1E,0x16,0x46,0x7F,0x00}, // 'E'
    {0x7F,0x46,0x16,0x1E,0x16,0x06,0x0F,0x00}, // 'F'
    {0x3C,0x66,0x03,0x03,0x73,0x66,0x7C,0x00}, // 'G'
    {0x33,0x33,0x33,0x3F,0x33,0x33,0x33,0x00}, // 'H'
    {0x1E,0x0C,0x0C,0x0C,0x0C,0x0C,0x1E,0x00}, // 'I'
    {0x78,0x30,0x30,0x30,0x33,0x33,0x1E,0x00}, // 'J'
    {0x67,0x66,0x36,0x1E,0x36,0x66,0x67,0x00}, // 'K'
    {0x0F,0x06,0x06,0x06,0x46,0x66,0x7F,0x00}, // 'L'
    {0x63,0x77,0x7F,0x7F,0x6B,0x63,0x63,0x00}, // 'M'
    {0x63,0x67,0x6F,0x7B,0x73,0x63,0x63,0x00}, // 'N'
    {0x1C,0x36,0x63,0x63,0x63,0x36,0x1C,0x00}, // 'O'
    {0x3F,0x66,0x66,0x3E,0x06,0x06,0x0F,0x00}, // 'P'
    {0x1E,0x33,0x33,0x33,0x3B,0x1E,0x38,0x00}, // 'Q'
    {0x3F,0x66,0x66,0x3E,0x36,0x66,0x67,0x00}, // 'R'
    {0x1E,0x33,0x07,0x0E,0x38,0x33,0x1E,0x00}, // 'S'
    {0x3F,0x2D,0x0C,0x0C,0x0C,0x0C,0x1E,0x00}, // 'T'
    {0x33,0x33,0x33,0x33,0x33,0x33,0x3F,0x00}, // 'U'
    {0x33,0x33,0x33,0x33,0x33,0x1E,0x0C,0x00}, // 'V'
    {0x63,0x63,0x63,0x6B,0x7F,0x77,0x63,0x00}, // 'W'
    {0x63,0x63,0x36,0x1C,0x1C,0x36,0x63,0x00}, // 'X'
    {0x33,0x33,0x33,0x1E,0x0C,0x0C,0x1E,0x00}, // 'Y'
    {0x7F,0x63,0x31,0x18,0x4C,0x66,0x7F,0x00}, // 'Z'
    {0x1E,0x06,0x06,0x06,0x06,0x06,0x1E,0x00}, // '['
    {0x03,0x06,0x0C,0x18,0x30,0x60,0x40,0x00}, // '\'
    {0x1E,0x18,0x18,0x18,0x18,0x18,0x1E,0x00}, // ']'
    {0x08,0x1C,0x36,0x63,0x00,0x00,0x00,0x00}, // '^'
    {0x00,0x00,0x00,0x00,0x00,0x00,0x00,0xFF}, // '_'
    {0x0C,0x0C,0x18,0x00,0x00,0x00,0x00,0x00}, // '`'
    {0x00,0x00,0x1E,0x30,0x3E,0x33,0x6E,0x00}, // 'a'
    {0x07,0x06,0x06,0x3E,0x66,0x66,0x3B,0x00}, // 'b'
    {0x00,0x00,0x1E,0x33,0x03,0x33,0x1E,0x00}, // 'c'
    {0x38,0x30,0x30,0x3E,0x33,0x33,0x6E,0x00}, // 'd'
    {0x00,0x00,0x1E,0x33,0x3F,0x03,0x1E,0x00}, // 'e'
    {0x1C,0x36,0x06,0x0F,0x06,0x06,0x0F,0x00}, // 'f'
    {0x00,0x00,0x6E,0x33,0x33,0x3E,0x30,0x1F}, // 'g'
    {0x07,0x06,0x36,0x6E,0x66,0x66,0x67,0x00}, // 'h'
    {0x0C,0x00,0x0E,0x0C,0x0C,0x0C,0x1E,0x00}, // 'i'
    {0x30,0x00,0x30,0x30,0x30,0x33,0x33,0x1E}, // 'j'
    {0x07,0x06,0x66,0x36,0x1E,0x36,0x67,0x00}, // 'k'
    {0x0E,0x0C,0x0C,0x0C,0x0C,0x0C,0x1E,0x00}, // 'l'
    {0x00,0x00,0x33,0x7F,0x7F,0x6B,0x63,0x00}, // 'm'
    {0x00,0x00,0x1F,0x33,0x33,0x33,0x33,0x00}, // 'n'
    {0x00,0x00,0x1E,0x33,0x33,0x33,0x1E,0x00}, // 'o'
    {0x00,0x00,0x3B,0x66,0x66,0x3E,0x06,0x0F}, // 'p'
    {0x00,0x00,0x6E,0x33,0x33,0x3E,0x30,0x78}, // 'q'
    {0x00,0x00,0x3B,0x6E,0x66,0x06,0x0F,0x00}, // 'r'
    {0x00,0x00,0x3E,0x03,0x1E,0x30,0x1F,0x00}, // 's'
    {0x08,0x0C,0x3E,0x0C,0x0C,0x2C,0x18,0x00}, // 't'
    {0x00,0x00,0x33,0x33,0x33,0x33,0x6E,0x00}, // 'u'
    {0x00,0x00,0x33,0x33,0x33,0x1E,0x0C,0x00}, // 'v'
    {0x00,0x00,0x63,0x6B,0x7F,0x7F,0x36,0x00}, // 'w'
    {0x00,0x00,0x63,0x36,0x1C,0x36,0x63,0x00}, // 'x'
    {0x00,0x00,0x33,0x33,0x33,0x3E,0x30,0x1F}, // 'y'
    {0x00,0x00,0x3F,0x19,0x0C,0x26,0x3F,0x00}, // 'z'
    {0x38,0x0C,0x0C,0x07,0x0C,0x0C,0x38,0x00}, // '{'
    {0x18,0x18,0x18,0x00,0x18,0x18,0x18,0x00}, // '|'
    {0x07,0x0C,0x0C,0x38,0x0C,0x0C,0x07,0x00}, // '}'
    {0x6E,0x3B,0x00,0x00,0x00,0x00,0x00,0x00}, // '~'
};

struct Vertex2D {
    float x, y;
    float u, v;
    float r, g, b, a;
};

struct ScreenCB {
    float width;
    float height;
    float pad[2];
};

const char* kOverlayHlsl = R"(
cbuffer ScreenParams : register(b0) {
    float2 screenSize;
    float2 pad;
};

struct VS_IN {
    float2 pos : POSITION;
    float2 uv  : TEXCOORD0;
    float4 col : COLOR0;
};

struct PS_IN {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
    float4 col : COLOR0;
};

PS_IN VSMain(VS_IN input) {
    PS_IN o;
    float ndcX = (input.pos.x / screenSize.x) * 2.0f - 1.0f;
    float ndcY = 1.0f - (input.pos.y / screenSize.y) * 2.0f;
    o.pos = float4(ndcX, ndcY, 0.0f, 1.0f);
    o.uv = input.uv;
    o.col = input.col;
    return o;
}

Texture2D<float> fontTex : register(t0);
SamplerState fontSamp : register(s0);

float4 PSMain(PS_IN input) : SV_TARGET {
    if (input.uv.x < 0.0f) {
        return input.col;
    }
    float alpha = fontTex.Sample(fontSamp, input.uv);
    return float4(input.col.rgb, input.col.a * alpha);
}
)";

// Font atlas: 16x6 grid of 8x8 glyphs = 128x48
constexpr UINT kAtlasCols = 16;
constexpr UINT kAtlasRows = 6;
constexpr UINT kAtlasW = kAtlasCols * 8;
constexpr UINT kAtlasH = kAtlasRows * 8;

struct Dx11State {
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    ID3D11On12Device* d3d11on12 = nullptr;
    ID3D12Device* d3d12_device = nullptr;
    IDXGISwapChain3* swap_chain3 = nullptr;
    std::vector<ID3D11Resource*> wrapped_rts;
    std::vector<ID3D11RenderTargetView*> rtvs;

    ID3D11VertexShader* vs = nullptr;
    ID3D11PixelShader* ps = nullptr;
    ID3D11InputLayout* layout = nullptr;
    ID3D11Buffer* vb = nullptr;
    ID3D11Buffer* cb = nullptr;
    ID3D11Texture2D* font_tex = nullptr;
    ID3D11ShaderResourceView* font_srv = nullptr;
    ID3D11SamplerState* sampler = nullptr;
    ID3D11BlendState* blend = nullptr;
    ID3D11DepthStencilState* depth = nullptr;
    ID3D11RasterizerState* rast = nullptr;
    UINT width = 0;
    UINT height = 0;
    bool pipeline_ready = false;
    bool pipeline_failed = false;

    HWND hwnd = nullptr;
    std::atomic<WNDPROC> orig_wndproc{nullptr};
    std::atomic<int> mouse_x{0};
    std::atomic<int> mouse_y{0};
};

Dx11State g_dx;
void** g_swapchain_vtable = nullptr;
void** g_cmdqueue_vtable = nullptr;
std::atomic<ID3D12CommandQueue*> g_captured_d3d12_queue{nullptr};

using PresentFn = HRESULT(__stdcall*)(IDXGISwapChain*, UINT, UINT);
using ResizeBuffersFn = HRESULT(__stdcall*)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
using ResizeBuffers1Fn = HRESULT(__stdcall*)(
    IDXGISwapChain3*, UINT, UINT, UINT, DXGI_FORMAT, UINT, const UINT*, IUnknown* const*);
using Present1Fn = HRESULT(__stdcall*)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
using ExecuteCommandListsFn = void(__stdcall*)(ID3D12CommandQueue*, UINT, ID3D12CommandList* const*);

PresentFn g_orig_present = nullptr;
ResizeBuffersFn g_orig_resize = nullptr;
ResizeBuffers1Fn g_orig_resize1 = nullptr;
Present1Fn g_orig_present1 = nullptr;
ExecuteCommandListsFn g_orig_execute_cmd_lists = nullptr;

thread_local bool g_in_present = false;
std::atomic<bool> g_logged_present_entry{false};
std::atomic<bool> g_logged_present1_entry{false};
std::atomic<bool> g_logged_resize_entry{false};
std::atomic<bool> g_logged_resize1_entry{false};
std::atomic<bool> g_logged_device_check{false};
std::atomic<bool> g_logged_pipeline_status{false};
std::atomic<bool> g_umg_dump_done{false};
std::atomic<bool> g_umg_dump_manual_requested{false};
std::filesystem::path g_umg_dump_path;
std::mutex g_umg_dump_mutex;

bool is_valid_user_ptr(const void* ptr) {
    const auto addr = reinterpret_cast<uintptr_t>(ptr);
    return addr > 0x10000ULL && addr < 0x7FFFFFFFFFFFULL;
}

bool contains_ci(std::string_view haystack, std::string_view needle) {
    if (needle.empty() || haystack.size() < needle.size()) {
        return false;
    }
    auto it = std::search(
        haystack.begin(), haystack.end(),
        needle.begin(), needle.end(),
        [](char a, char b) {
            return std::tolower(static_cast<unsigned char>(a)) ==
                   std::tolower(static_cast<unsigned char>(b));
        });
    return it != haystack.end();
}

// POD-only SEH helpers (no C++ objects with destructors inside __try)
bool seh_read_uobject_ptrs(const UObject* obj, UClass** out_cls, FField** out_props, UField** out_children) {
    if (!is_valid_user_ptr(obj)) {
        return false;
    }
    __try {
        if (out_cls) *out_cls = obj->ClassPrivate;
        if (out_props) *out_props = reinterpret_cast<const UStruct*>(obj)->ChildProperties;
        if (out_children) *out_children = reinterpret_cast<const UStruct*>(obj)->Children;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_fproperty(
    const FField* prop,
    FName* out_name,
    int32_t* out_offset,
    int32_t* out_size,
    FField** out_next) {
    if (!is_valid_user_ptr(prop)) {
        return false;
    }
    __try {
        const auto* fp = static_cast<const FProperty*>(prop);
        *out_name = fp->NamePrivate;
        *out_offset = fp->Offset_Internal;
        *out_size = fp->ElementSize;
        *out_next = fp->Next;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_ufield(const UField* field, UField** out_next) {
    if (!is_valid_user_ptr(field)) {
        return false;
    }
    __try {
        *out_next = field->Next;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_read_fname_to_buf(const FNamePool* pool, FName name, char* out_buf, size_t out_cap) {
    if (!is_valid_user_ptr(pool) || !out_buf || out_cap == 0) {
        return false;
    }
    FNameEntryHeader hdr{};
    char ansi_tmp[1024]{};
    wchar_t wide_tmp[1024]{};
    bool ok = false;
    __try {
        const FNameEntry* entry = pool->get_entry(name.ComparisonIndex);
        if (is_valid_user_ptr(entry)) {
            hdr = entry->Header;
            if (hdr.Len > 0 && hdr.Len < 1024) {
                if (!hdr.bIsWide) {
                    std::memcpy(ansi_tmp, entry->AnsiName, hdr.Len);
                } else {
                    std::memcpy(wide_tmp, entry->WideName, static_cast<size_t>(hdr.Len) * sizeof(wchar_t));
                }
                ok = true;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        ok = false;
    }
    if (!ok) {
        out_buf[0] = '\0';
        return false;
    }
    size_t written = 0;
    if (!hdr.bIsWide) {
        written = (std::min)(static_cast<size_t>(hdr.Len), out_cap - 1);
        std::memcpy(out_buf, ansi_tmp, written);
        out_buf[written] = '\0';
    } else {
        int n = WideCharToMultiByte(CP_UTF8, 0, wide_tmp, static_cast<int>(hdr.Len), out_buf, static_cast<int>(out_cap - 1), nullptr, nullptr);
        if (n <= 0) {
            out_buf[0] = '\0';
            return false;
        }
        written = static_cast<size_t>(n);
        out_buf[written] = '\0';
    }
    if (name.Number > 0 && written + 12 < out_cap) {
        std::snprintf(out_buf + written, out_cap - written, "_%u", name.Number - 1);
    }
    return true;
}

bool seh_read_uobject_basic(const UObject* obj, FName* out_name, UClass** out_cls, UObject** out_outer) {
    if (!is_valid_user_ptr(obj)) {
        return false;
    }
    __try {
        if (out_name) *out_name = obj->NamePrivate;
        if (out_cls) *out_cls = obj->ClassPrivate;
        if (out_outer) *out_outer = obj->OuterPrivate;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool seh_get_object_name(const UE5Context& ue, const UObject* obj, char* out_buf, size_t out_cap) {
    FName name{};
    if (!seh_read_uobject_basic(obj, &name, nullptr, nullptr)) {
        return false;
    }
    return seh_read_fname_to_buf(ue.gnames(), name, out_buf, out_cap);
}

bool seh_get_object_full_name(const UE5Context& ue, const UObject* obj, char* out_buf, size_t out_cap) {
    FName self_name{};
    UClass* cls = nullptr;
    UObject* outer = nullptr;
    if (!seh_read_uobject_basic(obj, &self_name, &cls, &outer) || !is_valid_user_ptr(cls)) {
        return false;
    }

    char cls_buf[256]{};
    if (!seh_get_object_name(ue, cls, cls_buf, sizeof(cls_buf))) {
        return false;
    }

    char self_buf[256]{};
    if (!seh_read_fname_to_buf(ue.gnames(), self_name, self_buf, sizeof(self_buf))) {
        return false;
    }

    // Collect up to 8 outer names safely
    std::string outers;
    UObject* cur = outer;
    for (int depth = 0; depth < 8 && is_valid_user_ptr(cur); ++depth) {
        FName o_name{};
        UObject* o_next = nullptr;
        if (!seh_read_uobject_basic(cur, &o_name, nullptr, &o_next)) break;
        char o_buf[256]{};
        if (!seh_read_fname_to_buf(ue.gnames(), o_name, o_buf, sizeof(o_buf))) break;
        outers = std::string(o_buf) + "." + outers;
        cur = o_next;
    }

    std::string full = std::string(cls_buf) + " " + outers + self_buf;
    size_t n = (std::min)(full.size(), out_cap - 1);
    std::memcpy(out_buf, full.data(), n);
    out_buf[n] = '\0';
    return true;
}

bool seh_read_vtable_slots(const UObject* obj, int start_idx, int count, uintptr_t* out_slots) {
    if (!is_valid_user_ptr(obj) || !out_slots || count <= 0) {
        return false;
    }
    __try {
        void** vt = obj->VTable;
        if (!is_valid_user_ptr(vt)) {
            return false;
        }
        for (int i = 0; i < count; ++i) {
            out_slots[i] = reinterpret_cast<uintptr_t>(vt[start_idx + i]);
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void run_umg_discovery_dump() {
    std::filesystem::path out_path;
    {
        std::lock_guard<std::mutex> lock(g_umg_dump_mutex);
        out_path = g_umg_dump_path;
    }
    if (out_path.empty()) {
        return;
    }

    auto& ue = UE5Context::instance();
    const int32_t count = ue.get_object_count();
    if (count <= 0) {
        return;
    }

    std::error_code ec;
    if (out_path.has_parent_path()) {
        std::filesystem::create_directories(out_path.parent_path(), ec);
    }

    std::ofstream ofs(out_path, std::ios::out | std::ios::trunc);
    if (!ofs.is_open()) {
        Logger::instance().error("UMG", "Failed to open umg_dump.txt for writing.");
        return;
    }

    ofs << "Longhouse UMG / MainMenu Discovery Dump (GObjects=" << count << ")\n";
    ofs << "====================================================================\n\n";

    const uintptr_t base_addr = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    const uintptr_t pe_addr = ue.process_event_address();
    ofs << "GameBase=0x" << std::hex << base_addr
        << ", Current ProcessEvent=0x" << pe_addr
        << " (RVA=0x" << (pe_addr > base_addr ? (pe_addr - base_addr) : 0) << ")\n";

    if (UObject* obj0 = ue.get_object_by_index(0); is_valid_user_ptr(obj0)) {
        uintptr_t slots[16]{};
        if (seh_read_vtable_slots(obj0, 60, 16, slots)) {
            ofs << "GObjects[0] VTable[60..75] RVAs:\n";
            for (int k = 0; k < 16; ++k) {
                uintptr_t rva = (slots[k] > base_addr) ? (slots[k] - base_addr) : 0;
                ofs << "  [" << std::dec << (60 + k) << "] 0x" << std::hex << slots[k]
                    << " (RVA=0x" << rva << ")\n";
            }
            ofs << std::dec << "\n";
        }
    }

    static constexpr const char* kKeywords[] = {
        "MainMenu", "Menu", "Button", "Credits", "Settings", "UI_", "WBP_", "WidgetTree"
    };

    char name_buf[1024]{};
    char cls_buf[256]{};
    char child_buf[256]{};
    size_t matched_entries = 0;

    for (int32_t i = 0; i < count; ++i) {
        UObject* obj = ue.get_object_by_index(i);
        if (!is_valid_user_ptr(obj)) continue;

        if (!seh_get_object_full_name(ue, obj, name_buf, sizeof(name_buf))) continue;
        std::string_view full_name(name_buf);

        bool matched = false;
        for (const char* kw : kKeywords) {
            if (contains_ci(full_name, kw)) {
                matched = true;
                break;
            }
        }
        if (!matched) continue;

        ++matched_entries;
        ofs << "[" << i << "] " << full_name << " (0x" << std::hex << reinterpret_cast<uintptr_t>(obj) << std::dec << ")\n";

        UClass* cls = nullptr;
        FField* child_props = nullptr;
        UField* children = nullptr;
        if (!seh_read_uobject_ptrs(obj, &cls, &child_props, &children)) continue;

        cls_buf[0] = '\0';
        if (is_valid_user_ptr(cls)) {
            seh_get_object_name(ue, cls, cls_buf, sizeof(cls_buf));
        }
        std::string_view cls_name(cls_buf);
        const bool is_class_like = (cls_name == "Class" || cls_name == "WidgetBlueprintGeneratedClass");

        if (is_class_like && (contains_ci(full_name, "MainMenu") || contains_ci(full_name, "Button"))) {
            for (FField* prop = child_props; is_valid_user_ptr(prop);) {
                FName pname{};
                int32_t offset = 0;
                int32_t elem_size = 0;
                FField* next_prop = nullptr;
                if (!seh_read_fproperty(prop, &pname, &offset, &elem_size, &next_prop)) break;

                std::string pname_str = ue.gnames() ? ue.gnames()->to_string(pname) : "";
                ofs << "    FProperty: " << pname_str
                    << " (Offset=0x" << std::hex << offset << std::dec
                    << ", Size=" << elem_size << ")\n";
                prop = next_prop;
            }

            for (UField* child = children; is_valid_user_ptr(child);) {
                if (seh_get_object_name(ue, child, child_buf, sizeof(child_buf))) {
                    ofs << "    UFunction: " << child_buf << "\n";
                }
                UField* next_child = nullptr;
                if (!seh_read_ufield(child, &next_child)) break;
                child = next_child;
            }
        }
    }

    ofs.flush();
    Logger::instance().info("UMG", "Wrote umg_dump.txt (" + std::to_string(matched_entries) + " entries).");
}

using D3D11CreateDeviceAndSwapChainFn = HRESULT(WINAPI*)(
    IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*, UINT,
    UINT, const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**, ID3D11Device**,
    D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);

using D3D11On12CreateDeviceFn = HRESULT(WINAPI*)(
    IUnknown*, UINT, const D3D_FEATURE_LEVEL*, UINT, IUnknown* const*, UINT,
    UINT, ID3D11Device**, ID3D11DeviceContext**, D3D_FEATURE_LEVEL*);

using D3D12CreateDeviceFn = HRESULT(WINAPI*)(
    IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);

using D3DCompileFn = HRESULT(WINAPI*)(
    LPCVOID, SIZE_T, LPCSTR, const D3D_SHADER_MACRO*, ID3DInclude*,
    LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);

bool patch_vtable_slot(void** vtable, size_t slot, void* new_fn, void** out_old_fn) {
    if (!vtable || !new_fn) {
        return false;
    }
    DWORD old_prot = 0;
    if (!VirtualProtect(&vtable[slot], sizeof(void*), PAGE_READWRITE, &old_prot)) {
        return false;
    }
    if (out_old_fn) {
        *out_old_fn = vtable[slot];
    }
    vtable[slot] = new_fn;
    VirtualProtect(&vtable[slot], sizeof(void*), old_prot, &old_prot);
    return true;
}

template <typename T>
void safe_release(T*& ptr) {
    if (ptr) {
        ptr->Release();
        ptr = nullptr;
    }
}

bool point_in_button(int x, int y) {
    return x >= static_cast<int>(kBtnX) && x <= static_cast<int>(kBtnX + kBtnW) &&
           y >= static_cast<int>(kBtnY) && y <= static_cast<int>(kBtnY + kBtnH);
}

std::string read_clipboard_utf8() {
    if (!OpenClipboard(nullptr)) {
        return {};
    }
    std::string result;
    HANDLE hdata = GetClipboardData(CF_UNICODETEXT);
    if (hdata) {
        const wchar_t* wstr = static_cast<const wchar_t*>(GlobalLock(hdata));
        if (wstr) {
            const int wlen = static_cast<int>(wcslen(wstr));
            if (wlen > 0) {
                const int needed = WideCharToMultiByte(CP_UTF8, 0, wstr, wlen, nullptr, 0, nullptr, nullptr);
                if (needed > 0) {
                    result.resize(static_cast<size_t>(needed));
                    WideCharToMultiByte(CP_UTF8, 0, wstr, wlen, result.data(), needed, nullptr, nullptr);
                }
            }
            GlobalUnlock(hdata);
        }
    }
    CloseClipboard();
    return result;
}

LRESULT CALLBACK wndproc_hook(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    switch (msg) {
        case WM_KILLFOCUS: {
            if (HookManager::instance().is_text_input_captured()) {
                HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_FOCUS_LOST, 0, nullptr);
            }
            HookManager::instance().dispatch_key_event(0, -1);
            break;
        }
        case WM_MOUSEMOVE: {
            g_dx.mouse_x.store(static_cast<int>(static_cast<short>(LOWORD(lparam))), std::memory_order_relaxed);
            g_dx.mouse_y.store(static_cast<int>(static_cast<short>(HIWORD(lparam))), std::memory_order_relaxed);
            break;
        }
        case WM_LBUTTONDOWN: {
            const int x = static_cast<int>(static_cast<short>(LOWORD(lparam)));
            const int y = static_cast<int>(static_cast<short>(HIWORD(lparam)));
            g_dx.mouse_x.store(x, std::memory_order_relaxed);
            g_dx.mouse_y.store(y, std::memory_order_relaxed);
            if (OverlayManager::instance().is_panel_open() && point_in_button(x, y)) {
                OverlayManager::instance().toggle_panel();
                return 0;
            }
            break;
        }
        case WM_CHAR: {
            if (UmgMenuManager::instance().is_editing_string()) {
                const wchar_t ch = static_cast<wchar_t>(wparam);
                if (ch >= 0x20) {
                    UmgMenuManager::instance().handle_edit_char(ch);
                }
                return 0;
            }
            if (HookManager::instance().is_text_input_captured()) {
                const wchar_t ch = static_cast<wchar_t>(wparam);
                if (ch >= 0x20 && ch != 0x7F) {
                    char utf8_buf[8]{};
                    int n = WideCharToMultiByte(CP_UTF8, 0, &ch, 1, utf8_buf, static_cast<int>(sizeof(utf8_buf) - 1), nullptr, nullptr);
                    if (n > 0) {
                        utf8_buf[n] = '\0';
                        HookManager::instance().dispatch_text_input_event(
                            LH_TEXT_INPUT_CHAR,
                            static_cast<uint32_t>(ch),
                            utf8_buf);
                    }
                }
                return 0;
            }
            break;
        }
        case WM_KEYDOWN:
        case WM_KEYUP: {
            if (UmgMenuManager::instance().is_editing_string()) {
                if (msg == WM_KEYDOWN) {
                    const bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
                    if (wparam == VK_BACK || wparam == VK_RETURN || wparam == VK_ESCAPE ||
                        (wparam == 'V' && ctrl)) {
                        UmgMenuManager::instance().handle_edit_key(static_cast<uint32_t>(wparam), ctrl);
                        return 0;
                    }
                }
            } else if (HookManager::instance().is_text_input_captured()) {
                if (msg == WM_KEYDOWN) {
                    const bool ctrl = (GetKeyState(VK_CONTROL) & 0x8000) != 0;
                    if (wparam == VK_BACK) {
                        HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_BACKSPACE, VK_BACK, nullptr);
                    } else if (wparam == VK_RETURN) {
                        HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_ENTER, VK_RETURN, nullptr);
                    } else if (wparam == VK_ESCAPE) {
                        HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_ESCAPE, VK_ESCAPE, nullptr);
                    } else if (wparam == VK_UP) {
                        HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_ARROW_UP, VK_UP, nullptr);
                    } else if (wparam == VK_DOWN) {
                        HookManager::instance().dispatch_text_input_event(LH_TEXT_INPUT_ARROW_DOWN, VK_DOWN, nullptr);
                    } else if (wparam == 'V' && ctrl) {
                        std::string clip = read_clipboard_utf8();
                        HookManager::instance().dispatch_text_input_event(
                            LH_TEXT_INPUT_PASTE_UTF8,
                            static_cast<uint32_t>('V'),
                            clip.c_str());
                    }
                }
                return 0;
            } else {
                const int32_t key_flags =
                    (msg == WM_KEYDOWN ? 1 : 0) |
                    ((GetKeyState(VK_CONTROL) & 0x8000) ? 2 : 0) |
                    ((GetKeyState(VK_SHIFT) & 0x8000) ? 4 : 0) |
                    ((GetKeyState(VK_MENU) & 0x8000) ? 8 : 0);
                HookManager::instance().dispatch_key_event(static_cast<int32_t>(wparam), key_flags);
            }
            break;
        }
        default:
            break;
    }
    WNDPROC orig = g_dx.orig_wndproc.load(std::memory_order_acquire);
    return orig ? CallWindowProcW(orig, hwnd, msg, wparam, lparam) : DefWindowProcW(hwnd, msg, wparam, lparam);
}

void release_rtv() {
    for (auto*& rtv : g_dx.rtvs) {
        safe_release(rtv);
    }
    g_dx.rtvs.clear();
    for (auto*& res : g_dx.wrapped_rts) {
        safe_release(res);
    }
    g_dx.wrapped_rts.clear();
    if (g_dx.d3d11on12 && g_dx.context) {
        g_dx.context->Flush();
    }
    g_dx.width = 0;
    g_dx.height = 0;
}

void release_pipeline() {
    release_rtv();
    safe_release(g_dx.rast);
    safe_release(g_dx.depth);
    safe_release(g_dx.blend);
    safe_release(g_dx.sampler);
    safe_release(g_dx.font_srv);
    safe_release(g_dx.font_tex);
    safe_release(g_dx.cb);
    safe_release(g_dx.vb);
    safe_release(g_dx.layout);
    safe_release(g_dx.ps);
    safe_release(g_dx.vs);
    safe_release(g_dx.swap_chain3);
    safe_release(g_dx.d3d11on12);
    safe_release(g_dx.d3d12_device);
    safe_release(g_dx.context);
    safe_release(g_dx.device);
    g_dx.pipeline_ready = false;
}

bool ensure_pipeline(IDXGISwapChain* swap_chain) {
    if (g_dx.pipeline_failed) {
        return false;
    }

    if (!g_dx.device) {
        HRESULT hr11 = swap_chain->GetDevice(__uuidof(ID3D11Device), reinterpret_cast<void**>(&g_dx.device));
        if (SUCCEEDED(hr11) && g_dx.device) {
            if (!g_logged_device_check.exchange(true)) {
                Logger::instance().info("Overlay", "SwapChain->GetDevice(ID3D11Device) succeeded (DX11 mode).");
            }
            g_dx.device->GetImmediateContext(&g_dx.context);
        } else {
            if (!g_dx.d3d12_device) {
                HRESULT hr12 = swap_chain->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&g_dx.d3d12_device));
                if (!g_logged_device_check.exchange(true)) {
                    char msg[160]{};
                    std::snprintf(msg, sizeof(msg), "DX11 hr=0x%08lX, DX12 GetDevice hr=0x%08lX", static_cast<unsigned long>(hr11), static_cast<unsigned long>(hr12));
                    Logger::instance().info("Overlay", msg);
                }
                if (FAILED(hr12) || !g_dx.d3d12_device) {
                    g_dx.pipeline_failed = true;
                    return false;
                }
            }

            ID3D12CommandQueue* queue = g_captured_d3d12_queue.load(std::memory_order_acquire);
            if (!queue) {
                return false; // Wait until ExecuteCommandLists captures the DIRECT queue
            }

            HMODULE d3d11_mod = LoadLibraryW(L"d3d11.dll");
            auto create_11on12 = d3d11_mod
                ? reinterpret_cast<D3D11On12CreateDeviceFn>(GetProcAddress(d3d11_mod, "D3D11On12CreateDevice"))
                : nullptr;
            if (!create_11on12) {
                Logger::instance().error("Overlay", "Failed to resolve D3D11On12CreateDevice.");
                g_dx.pipeline_failed = true;
                return false;
            }

            IUnknown* queues[] = {queue};
            HRESULT hr_11on12 = create_11on12(
                g_dx.d3d12_device,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                nullptr,
                0,
                queues,
                1,
                0,
                &g_dx.device,
                &g_dx.context,
                nullptr);

            if (FAILED(hr_11on12) || !g_dx.device || !g_dx.context) {
                char msg[160]{};
                std::snprintf(msg, sizeof(msg), "D3D11On12CreateDevice failed hr=0x%08lX", static_cast<unsigned long>(hr_11on12));
                Logger::instance().error("Overlay", msg);
                g_dx.pipeline_failed = true;
                return false;
            }

            if (FAILED(g_dx.device->QueryInterface(__uuidof(ID3D11On12Device), reinterpret_cast<void**>(&g_dx.d3d11on12))) || !g_dx.d3d11on12) {
                Logger::instance().error("Overlay", "Failed to query ID3D11On12Device.");
                g_dx.pipeline_failed = true;
                return false;
            }

            swap_chain->QueryInterface(__uuidof(IDXGISwapChain3), reinterpret_cast<void**>(&g_dx.swap_chain3));
            Logger::instance().info("Overlay", "D3D11On12 device initialized successfully.");
        }
    }

    DXGI_SWAP_CHAIN_DESC sd{};
    if (FAILED(swap_chain->GetDesc(&sd))) {
        return false;
    }

    if (sd.OutputWindow && !g_dx.orig_wndproc.load(std::memory_order_acquire)) {
        g_dx.hwnd = sd.OutputWindow;
        WNDPROC prev = reinterpret_cast<WNDPROC>(
            SetWindowLongPtrW(g_dx.hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(&wndproc_hook)));
        g_dx.orig_wndproc.store(prev, std::memory_order_release);
    }

    const UINT w = sd.BufferDesc.Width;
    const UINT h = sd.BufferDesc.Height;
    if (w == 0 || h == 0) {
        return false;
    }

    if (g_dx.rtvs.empty() || g_dx.width != w || g_dx.height != h) {
        release_rtv();
        if (g_dx.d3d11on12) {
            const UINT count = std::max<UINT>(1, sd.BufferCount);
            g_dx.wrapped_rts.resize(count, nullptr);
            g_dx.rtvs.resize(count, nullptr);
            D3D11_RESOURCE_FLAGS d11_flags{};
            d11_flags.BindFlags = D3D11_BIND_RENDER_TARGET;

            for (UINT i = 0; i < count; ++i) {
                ID3D12Resource* d3d12_bb = nullptr;
                if (SUCCEEDED(swap_chain->GetBuffer(i, __uuidof(ID3D12Resource), reinterpret_cast<void**>(&d3d12_bb))) && d3d12_bb) {
                    if (SUCCEEDED(g_dx.d3d11on12->CreateWrappedResource(
                            d3d12_bb,
                            &d11_flags,
                            D3D12_RESOURCE_STATE_PRESENT,
                            D3D12_RESOURCE_STATE_PRESENT,
                            __uuidof(ID3D11Resource),
                            reinterpret_cast<void**>(&g_dx.wrapped_rts[i]))) && g_dx.wrapped_rts[i]) {
                        g_dx.device->CreateRenderTargetView(g_dx.wrapped_rts[i], nullptr, &g_dx.rtvs[i]);
                    }
                    d3d12_bb->Release();
                }
            }
        } else {
            ID3D11Texture2D* backbuffer = nullptr;
            if (SUCCEEDED(swap_chain->GetBuffer(0, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(&backbuffer))) && backbuffer) {
                ID3D11RenderTargetView* rtv = nullptr;
                g_dx.device->CreateRenderTargetView(backbuffer, nullptr, &rtv);
                backbuffer->Release();
                if (rtv) {
                    g_dx.rtvs.push_back(rtv);
                }
            }
        }
        g_dx.width = w;
        g_dx.height = h;
    }

    if (g_dx.pipeline_ready) {
        return !g_dx.rtvs.empty() && g_dx.rtvs[0] != nullptr;
    }

    HMODULE compiler_mod = LoadLibraryW(L"d3dcompiler_47.dll");
    auto compile_fn = compiler_mod
        ? reinterpret_cast<D3DCompileFn>(GetProcAddress(compiler_mod, "D3DCompile"))
        : nullptr;
    if (!compile_fn) {
        Logger::instance().error("Overlay", "Failed to load d3dcompiler_47.dll / D3DCompile.");
        g_dx.pipeline_failed = true;
        return false;
    }

    ID3DBlob* vs_blob = nullptr;
    ID3DBlob* ps_blob = nullptr;
    ID3DBlob* err_blob = nullptr;
    const size_t hlsl_len = std::strlen(kOverlayHlsl);

    HRESULT hr_vs = compile_fn(kOverlayHlsl, hlsl_len, "overlay.hlsl", nullptr, nullptr, "VSMain", "vs_4_0", 0, 0, &vs_blob, &err_blob);
    safe_release(err_blob);
    HRESULT hr_ps = compile_fn(kOverlayHlsl, hlsl_len, "overlay.hlsl", nullptr, nullptr, "PSMain", "ps_4_0", 0, 0, &ps_blob, &err_blob);
    safe_release(err_blob);

    if (FAILED(hr_vs) || FAILED(hr_ps) || !vs_blob || !ps_blob) {
        safe_release(vs_blob);
        safe_release(ps_blob);
        Logger::instance().error("Overlay", "HLSL shader compilation failed.");
        g_dx.pipeline_failed = true;
        return false;
    }

    g_dx.device->CreateVertexShader(vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), nullptr, &g_dx.vs);
    g_dx.device->CreatePixelShader(ps_blob->GetBufferPointer(), ps_blob->GetBufferSize(), nullptr, &g_dx.ps);

    D3D11_INPUT_ELEMENT_DESC ied[] = {
        {"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT,       0, 0,  D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT,       0, 8,  D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR",    0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 16, D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    g_dx.device->CreateInputLayout(ied, 3, vs_blob->GetBufferPointer(), vs_blob->GetBufferSize(), &g_dx.layout);
    safe_release(vs_blob);
    safe_release(ps_blob);

    // Dynamic vertex buffer (up to 16384 vertices)
    D3D11_BUFFER_DESC vbd{};
    vbd.ByteWidth = sizeof(Vertex2D) * 16384;
    vbd.Usage = D3D11_USAGE_DYNAMIC;
    vbd.BindFlags = D3D11_BIND_VERTEX_BUFFER;
    vbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    g_dx.device->CreateBuffer(&vbd, nullptr, &g_dx.vb);

    D3D11_BUFFER_DESC cbd{};
    cbd.ByteWidth = sizeof(ScreenCB);
    cbd.Usage = D3D11_USAGE_DYNAMIC;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    g_dx.device->CreateBuffer(&cbd, nullptr, &g_dx.cb);

    // Build 8x8 ASCII font atlas
    std::array<uint8_t, kAtlasW * kAtlasH> atlas{};
    for (int ch = 0; ch < 95; ++ch) {
        const int col = ch % kAtlasCols;
        const int row = ch / kAtlasCols;
        for (int py = 0; py < 8; ++py) {
            const uint8_t bits = kFont8x8[ch][py];
            for (int px = 0; px < 8; ++px) {
                // MSB is leftmost pixel in this font table? Wait: let's check 'A': {0x0C, 0x1E, ...}
                // Wait: 0x0C = 00001100, 0x1E = 00011110, 0x33 = 00110011 -> LSB is leftmost!
                const bool on = ((bits >> px) & 1) != 0;
                const UINT ax = static_cast<UINT>(col * 8 + px);
                const UINT ay = static_cast<UINT>(row * 8 + py);
                atlas[ay * kAtlasW + ax] = on ? 255 : 0;
            }
        }
    }

    D3D11_TEXTURE2D_DESC td{};
    td.Width = kAtlasW;
    td.Height = kAtlasH;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_R8_UNORM;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_IMMUTABLE;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;

    D3D11_SUBRESOURCE_DATA init_data{};
    init_data.pSysMem = atlas.data();
    init_data.SysMemPitch = kAtlasW;
    g_dx.device->CreateTexture2D(&td, &init_data, &g_dx.font_tex);
    if (g_dx.font_tex) {
        g_dx.device->CreateShaderResourceView(g_dx.font_tex, nullptr, &g_dx.font_srv);
    }

    D3D11_SAMPLER_DESC sd_samp{};
    sd_samp.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT;
    sd_samp.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd_samp.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd_samp.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    g_dx.device->CreateSamplerState(&sd_samp, &g_dx.sampler);

    D3D11_BLEND_DESC bd{};
    bd.RenderTarget[0].BlendEnable = TRUE;
    bd.RenderTarget[0].SrcBlend = D3D11_BLEND_SRC_ALPHA;
    bd.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    bd.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
    bd.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
    bd.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    bd.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
    bd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    g_dx.device->CreateBlendState(&bd, &g_dx.blend);

    D3D11_DEPTH_STENCIL_DESC dsd{};
    dsd.DepthEnable = FALSE;
    dsd.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
    g_dx.device->CreateDepthStencilState(&dsd, &g_dx.depth);

    D3D11_RASTERIZER_DESC rd{};
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.ScissorEnable = FALSE;
    rd.DepthClipEnable = TRUE;
    g_dx.device->CreateRasterizerState(&rd, &g_dx.rast);

    g_dx.pipeline_ready = (g_dx.vs && g_dx.ps && g_dx.layout && g_dx.vb && g_dx.cb && g_dx.font_srv);
    if (!g_logged_pipeline_status.exchange(true)) {
        char msg[160]{};
        std::snprintf(
            msg,
            sizeof(msg),
            "Overlay pipeline_ready=%d, rtvs=%zu, backbuffer=%ux%u fmt=%u, dx12=%d",
            g_dx.pipeline_ready ? 1 : 0,
            g_dx.rtvs.size(),
            w,
            h,
            static_cast<unsigned>(sd.BufferDesc.Format),
            g_dx.d3d11on12 ? 1 : 0);
        Logger::instance().info("Overlay", msg);
    }
    return g_dx.pipeline_ready && !g_dx.rtvs.empty() && g_dx.rtvs[0] != nullptr;
}

void push_rect(std::vector<Vertex2D>& verts, float x, float y, float w, float h, Color4 c) {
    const float x1 = x, y1 = y, x2 = x + w, y2 = y + h;
    verts.push_back({x1, y1, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
    verts.push_back({x2, y1, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
    verts.push_back({x2, y2, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
    verts.push_back({x1, y1, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
    verts.push_back({x2, y2, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
    verts.push_back({x1, y2, -1.0f, -1.0f, c.r, c.g, c.b, c.a});
}

void push_border(std::vector<Vertex2D>& verts, float x, float y, float w, float h, float t, Color4 c) {
    push_rect(verts, x, y, w, t, c);
    push_rect(verts, x, y + h - t, w, t, c);
    push_rect(verts, x, y + t, t, h - 2 * t, c);
    push_rect(verts, x + w - t, y + t, t, h - 2 * t, c);
}

void push_text(std::vector<Vertex2D>& verts, float x, float y, float scale, Color4 c, std::string_view text) {
    float cx = x;
    const float adv = 8.0f * scale;
    for (char ch : text) {
        if (ch < 32 || ch > 126) ch = '?';
        const int idx = ch - 32;
        const int col = idx % kAtlasCols;
        const int row = idx / kAtlasCols;
        const float u1 = static_cast<float>(col * 8) / static_cast<float>(kAtlasW);
        const float v1 = static_cast<float>(row * 8) / static_cast<float>(kAtlasH);
        const float u2 = static_cast<float>(col * 8 + 8) / static_cast<float>(kAtlasW);
        const float v2 = static_cast<float>(row * 8 + 8) / static_cast<float>(kAtlasH);

        const float x1 = cx, y1 = y, x2 = cx + adv, y2 = y + adv;
        verts.push_back({x1, y1, u1, v1, c.r, c.g, c.b, c.a});
        verts.push_back({x2, y1, u2, v1, c.r, c.g, c.b, c.a});
        verts.push_back({x2, y2, u2, v2, c.r, c.g, c.b, c.a});
        verts.push_back({x1, y1, u1, v1, c.r, c.g, c.b, c.a});
        verts.push_back({x2, y2, u2, v2, c.r, c.g, c.b, c.a});
        verts.push_back({x1, y2, u1, v2, c.r, c.g, c.b, c.a});
        cx += adv;
    }
}

void render_overlay(IDXGISwapChain* swap_chain) {
    if (GetAsyncKeyState(VK_F9) & 1) {
        Logger::instance().info("UMG", "F9 detected via GetAsyncKeyState.");
        g_umg_dump_done.store(false, std::memory_order_release);
        g_umg_dump_manual_requested.store(true, std::memory_order_release);
    }
    if (GetAsyncKeyState(VK_F10) & 1) {
        OverlayManager::instance().toggle_panel();
    }
    if ((GetAsyncKeyState(VK_ESCAPE) & 1) &&
        UmgMenuManager::instance().is_menu_open() &&
        !UmgMenuManager::instance().is_editing_string()) {
        UmgMenuManager::instance().request_close();
    }

    if (!ensure_pipeline(swap_chain)) {
        return;
    }

    auto& mgr = OverlayManager::instance();
    if (!mgr.is_panel_open()) {
        return;
    }

    std::vector<Vertex2D> verts;
    verts.reserve(2048);

    const bool hovered = point_in_button(
        g_dx.mouse_x.load(std::memory_order_relaxed),
        g_dx.mouse_y.load(std::memory_order_relaxed));

    // Top-left "Mods (Longhouse)" button (visible when panel is open via F10)
    push_rect(verts, kBtnX, kBtnY, kBtnW, kBtnH, hovered ? kColBgHover : kColBg);
    push_border(verts, kBtnX, kBtnY, kBtnW, kBtnH, 2.0f, kColGold);
    push_text(verts, kBtnX + 14.0f, kBtnY + 11.0f, 1.35f, kColText, "Mods (Longhouse)");

    // Expanded panel
    {
        const auto mods = mgr.mods();
        const std::string status_str = mgr.status();
        const size_t rows = std::max<size_t>(1, mods.size());
        const float panel_h = 84.0f + static_cast<float>(rows) * 26.0f + 16.0f;

        push_rect(verts, kPanelX, kPanelY, kPanelW, panel_h, kColPanelBg);
        push_border(verts, kPanelX, kPanelY, kPanelW, panel_h, 2.0f, kColGold);

        push_text(verts, kPanelX + 14.0f, kPanelY + 14.0f, 1.4f, kColGold, "Longhouse Mods");
        push_text(verts, kPanelX + kPanelW - 64.0f, kPanelY + 16.0f, 1.1f, kColMuted, "[F10]");
        push_text(verts, kPanelX + 14.0f, kPanelY + 40.0f, 1.1f, kColText, status_str);
        push_rect(verts, kPanelX + 12.0f, kPanelY + 62.0f, kPanelW - 24.0f, 1.0f, kColDivider);

        float row_y = kPanelY + 74.0f;
        if (mods.empty()) {
            push_text(verts, kPanelX + 14.0f, row_y, 1.15f, kColMuted, "No mods registered.");
        } else {
            for (const auto& m : mods) {
                std::string line = m.name + " v" + m.version;
                if (!m.author.empty()) {
                    line += " - " + m.author;
                }
                push_text(verts, kPanelX + 14.0f, row_y, 1.15f, kColText, line);
                row_y += 26.0f;
            }
        }
    }

    if (verts.empty() || verts.size() > 16384) {
        return;
    }

    // Validate backbuffer index & RTV BEFORE acquiring saved DX11 COM interfaces
    UINT bb_idx = 0;
    if (g_dx.d3d11on12 && g_dx.swap_chain3) {
        bb_idx = g_dx.swap_chain3->GetCurrentBackBufferIndex();
    }
    if (bb_idx >= g_dx.rtvs.size() || !g_dx.rtvs[bb_idx]) {
        return;
    }
    if (g_dx.d3d11on12 && (bb_idx >= g_dx.wrapped_rts.size() || !g_dx.wrapped_rts[bb_idx])) {
        return;
    }

    // Upload VB & CB
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (SUCCEEDED(g_dx.context->Map(g_dx.vb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
        std::memcpy(mapped.pData, verts.data(), verts.size() * sizeof(Vertex2D));
        g_dx.context->Unmap(g_dx.vb, 0);
    }
    if (SUCCEEDED(g_dx.context->Map(g_dx.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
        ScreenCB cb{static_cast<float>(g_dx.width), static_cast<float>(g_dx.height), {0.0f, 0.0f}};
        std::memcpy(mapped.pData, &cb, sizeof(cb));
        g_dx.context->Unmap(g_dx.cb, 0);
    }

    // Save DX11 pipeline state
    ID3D11RenderTargetView* prev_rtv = nullptr;
    ID3D11DepthStencilView* prev_dsv = nullptr;
    g_dx.context->OMGetRenderTargets(1, &prev_rtv, &prev_dsv);

    D3D11_VIEWPORT prev_vp{};
    UINT num_vp = 1;
    g_dx.context->RSGetViewports(&num_vp, &prev_vp);

    ID3D11BlendState* prev_blend = nullptr;
    FLOAT prev_bf[4]{};
    UINT prev_sm = 0;
    g_dx.context->OMGetBlendState(&prev_blend, prev_bf, &prev_sm);

    ID3D11DepthStencilState* prev_dss = nullptr;
    UINT prev_stencil = 0;
    g_dx.context->OMGetDepthStencilState(&prev_dss, &prev_stencil);

    ID3D11RasterizerState* prev_rs = nullptr;
    g_dx.context->RSGetState(&prev_rs);

    ID3D11VertexShader* prev_vs = nullptr;
    ID3D11PixelShader* prev_ps = nullptr;
    g_dx.context->VSGetShader(&prev_vs, nullptr, nullptr);
    g_dx.context->PSGetShader(&prev_ps, nullptr, nullptr);

    ID3D11InputLayout* prev_il = nullptr;
    g_dx.context->IAGetInputLayout(&prev_il);
    D3D11_PRIMITIVE_TOPOLOGY prev_topo{};
    g_dx.context->IAGetPrimitiveTopology(&prev_topo);

    if (g_dx.d3d11on12) {
        g_dx.d3d11on12->AcquireWrappedResources(&g_dx.wrapped_rts[bb_idx], 1);
    }

    // Draw overlay
    D3D11_VIEWPORT vp{0.0f, 0.0f, static_cast<float>(g_dx.width), static_cast<float>(g_dx.height), 0.0f, 1.0f};
    g_dx.context->OMSetRenderTargets(1, &g_dx.rtvs[bb_idx], nullptr);
    g_dx.context->RSSetViewports(1, &vp);
    g_dx.context->OMSetBlendState(g_dx.blend, nullptr, 0xFFFFFFFF);
    g_dx.context->OMSetDepthStencilState(g_dx.depth, 0);
    g_dx.context->RSSetState(g_dx.rast);

    UINT stride = sizeof(Vertex2D);
    UINT offset = 0;
    g_dx.context->IASetInputLayout(g_dx.layout);
    g_dx.context->IASetVertexBuffers(0, 1, &g_dx.vb, &stride, &offset);
    g_dx.context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

    g_dx.context->VSSetShader(g_dx.vs, nullptr, 0);
    g_dx.context->VSSetConstantBuffers(0, 1, &g_dx.cb);
    g_dx.context->PSSetShader(g_dx.ps, nullptr, 0);
    g_dx.context->PSSetShaderResources(0, 1, &g_dx.font_srv);
    g_dx.context->PSSetSamplers(0, 1, &g_dx.sampler);

    g_dx.context->Draw(static_cast<UINT>(verts.size()), 0);

    // Restore DX11 pipeline state
    g_dx.context->OMSetRenderTargets(1, &prev_rtv, prev_dsv);
    if (num_vp > 0) g_dx.context->RSSetViewports(num_vp, &prev_vp);
    g_dx.context->OMSetBlendState(prev_blend, prev_bf, prev_sm);
    g_dx.context->OMSetDepthStencilState(prev_dss, prev_stencil);
    g_dx.context->RSSetState(prev_rs);
    g_dx.context->VSSetShader(prev_vs, nullptr, 0);
    g_dx.context->PSSetShader(prev_ps, nullptr, 0);
    g_dx.context->IASetInputLayout(prev_il);
    g_dx.context->IASetPrimitiveTopology(prev_topo);

    safe_release(prev_rtv);
    safe_release(prev_dsv);
    safe_release(prev_blend);
    safe_release(prev_dss);
    safe_release(prev_rs);
    safe_release(prev_vs);
    safe_release(prev_ps);
    safe_release(prev_il);

    if (g_dx.d3d11on12) {
        g_dx.d3d11on12->ReleaseWrappedResources(&g_dx.wrapped_rts[bb_idx], 1);
        g_dx.context->Flush();
    }
}

void __stdcall execute_command_lists_detour(
    ID3D12CommandQueue* queue,
    UINT num_command_lists,
    ID3D12CommandList* const* command_lists) {
    if (queue && !g_captured_d3d12_queue.load(std::memory_order_relaxed)) {
        if (queue->GetDesc().Type == D3D12_COMMAND_LIST_TYPE_DIRECT) {
            bool matches_device = true;
            if (g_dx.d3d12_device) {
                ID3D12Device* qdev = nullptr;
                if (SUCCEEDED(queue->GetDevice(__uuidof(ID3D12Device), reinterpret_cast<void**>(&qdev))) && qdev) {
                    matches_device = (qdev == g_dx.d3d12_device);
                    qdev->Release();
                } else {
                    matches_device = false;
                }
            }
            if (matches_device) {
                ID3D12CommandQueue* expected = nullptr;
                if (g_captured_d3d12_queue.compare_exchange_strong(expected, queue, std::memory_order_release)) {
                    Logger::instance().info("Overlay", "Captured D3D12 DIRECT CommandQueue.");
                }
            }
        }
    }
    g_orig_execute_cmd_lists(queue, num_command_lists, command_lists);
}

HRESULT __stdcall present_detour(IDXGISwapChain* swap_chain, UINT sync_interval, UINT flags) {
    if (!g_logged_present_entry.exchange(true)) {
        Logger::instance().info("Overlay", "Entered IDXGISwapChain::Present (slot 8).");
    }
    if (!g_in_present) {
        g_in_present = true;
        render_overlay(swap_chain);
        g_in_present = false;
    }
    return g_orig_present(swap_chain, sync_interval, flags);
}

HRESULT __stdcall present1_detour(
    IDXGISwapChain1* swap_chain,
    UINT sync_interval,
    UINT present_flags,
    const DXGI_PRESENT_PARAMETERS* present_params) {
    if (!g_logged_present1_entry.exchange(true)) {
        Logger::instance().info("Overlay", "Entered IDXGISwapChain1::Present1 (slot 22).");
    }
    if (!g_in_present) {
        g_in_present = true;
        render_overlay(swap_chain);
        g_in_present = false;
    }
    return g_orig_present1(swap_chain, sync_interval, present_flags, present_params);
}

HRESULT __stdcall resize_buffers_detour(
    IDXGISwapChain* swap_chain,
    UINT buffer_count,
    UINT width,
    UINT height,
    DXGI_FORMAT new_format,
    UINT swapchain_flags) {
    if (!g_logged_resize_entry.exchange(true)) {
        Logger::instance().info("Overlay", "Entered IDXGISwapChain::ResizeBuffers (slot 13).");
    }
    release_rtv();
    return g_orig_resize(swap_chain, buffer_count, width, height, new_format, swapchain_flags);
}

HRESULT __stdcall resize_buffers1_detour(
    IDXGISwapChain3* swap_chain,
    UINT buffer_count,
    UINT width,
    UINT height,
    DXGI_FORMAT new_format,
    UINT swapchain_flags,
    const UINT* creation_node_mask,
    IUnknown* const* present_queue) {
    if (!g_logged_resize1_entry.exchange(true)) {
        Logger::instance().info("Overlay", "Entered IDXGISwapChain3::ResizeBuffers1 (slot 39).");
    }
    // UE 4.27 + XeSS Frame Generation (Medieval Dynasty 2.7.0.5) resizes through
    // IDXGISwapChain3::ResizeBuffers1, which bypasses the ResizeBuffers detour.
    // Our wrapped D3D11On12 back-buffer references must be released here too,
    // otherwise DXGI fails the resize with DXGI_ERROR_INVALID_CALL.
    release_rtv();
    return g_orig_resize1(
        swap_chain, buffer_count, width, height, new_format, swapchain_flags, creation_node_mask, present_queue);
}

} // namespace

OverlayManager& OverlayManager::instance() {
    static OverlayManager inst;
    return inst;
}

OverlayManager::~OverlayManager() {
    shutdown();
}

bool OverlayManager::initialize() {
    std::lock_guard<std::mutex> lock(data_mutex_);
    if (initialized_) {
        return true;
    }

    HMODULE d3d11_mod = LoadLibraryW(L"d3d11.dll");
    auto create_fn = d3d11_mod
        ? reinterpret_cast<D3D11CreateDeviceAndSwapChainFn>(
              GetProcAddress(d3d11_mod, "D3D11CreateDeviceAndSwapChain"))
        : nullptr;
    if (!create_fn) {
        Logger::instance().error("Overlay", "Failed to load d3d11.dll / D3D11CreateDeviceAndSwapChain.");
        return false;
    }

    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = GetModuleHandleW(nullptr);
    wc.lpszClassName = L"LonghouseDummyDx11Class";
    RegisterClassExW(&wc);

    HWND dummy_hwnd = CreateWindowExW(
        0, wc.lpszClassName, L"", WS_OVERLAPPEDWINDOW,
        0, 0, 100, 100, nullptr, nullptr, wc.hInstance, nullptr);
    if (!dummy_hwnd) {
        UnregisterClassW(wc.lpszClassName, wc.hInstance);
        return false;
    }

    DXGI_SWAP_CHAIN_DESC sd{};
    sd.BufferCount = 1;
    sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = dummy_hwnd;
    sd.SampleDesc.Count = 1;
    sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;

    IDXGISwapChain* dummy_sc = nullptr;
    ID3D11Device* dummy_dev = nullptr;
    ID3D11DeviceContext* dummy_ctx = nullptr;
    D3D_FEATURE_LEVEL fl{};

    HRESULT hr = create_fn(
        nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0,
        D3D11_SDK_VERSION, &sd, &dummy_sc, &dummy_dev, &fl, &dummy_ctx);

    if (FAILED(hr) || !dummy_sc) {
        DestroyWindow(dummy_hwnd);
        UnregisterClassW(wc.lpszClassName, wc.hInstance);
        Logger::instance().error("Overlay", "Dummy D3D11CreateDeviceAndSwapChain failed.");
        return false;
    }

    void** vtable = *reinterpret_cast<void***>(dummy_sc);
    g_swapchain_vtable = vtable;

    // Query IDXGISwapChain1 / IDXGISwapChain3 to verify Present1 (slot 22) and ResizeBuffers1 (slot 39) are present
    IDXGISwapChain1* dummy_sc1 = nullptr;
    bool has_sc1 = SUCCEEDED(dummy_sc->QueryInterface(__uuidof(IDXGISwapChain1), reinterpret_cast<void**>(&dummy_sc1))) && dummy_sc1;
    if (dummy_sc1) {
        dummy_sc1->Release();
    }
    IDXGISwapChain3* dummy_sc3 = nullptr;
    bool has_sc3 = SUCCEEDED(dummy_sc->QueryInterface(__uuidof(IDXGISwapChain3), reinterpret_cast<void**>(&dummy_sc3))) && dummy_sc3;
    if (dummy_sc3) {
        dummy_sc3->Release();
    }

    dummy_sc->Release();
    if (dummy_ctx) dummy_ctx->Release();
    if (dummy_dev) dummy_dev->Release();
    DestroyWindow(dummy_hwnd);
    UnregisterClassW(wc.lpszClassName, wc.hInstance);

    bool ok_p = patch_vtable_slot(vtable, 8, reinterpret_cast<void*>(&present_detour), reinterpret_cast<void**>(&g_orig_present));
    bool ok_r = patch_vtable_slot(vtable, 13, reinterpret_cast<void*>(&resize_buffers_detour), reinterpret_cast<void**>(&g_orig_resize));
    bool ok_p1 = false;
    if (has_sc1) {
        ok_p1 = patch_vtable_slot(vtable, 22, reinterpret_cast<void*>(&present1_detour), reinterpret_cast<void**>(&g_orig_present1));
    }
    bool ok_r1 = false;
    if (has_sc3) {
        ok_r1 = patch_vtable_slot(vtable, 39, reinterpret_cast<void*>(&resize_buffers1_detour), reinterpret_cast<void**>(&g_orig_resize1));
    }

    initialized_ = ok_p;
    if (initialized_) {
        char msg[192]{};
        std::snprintf(
            msg,
            sizeof(msg),
            "DXGI vtable hooks installed (Present=%d, ResizeBuffers=%d, Present1=%d, ResizeBuffers1=%d).",
            ok_p ? 1 : 0,
            ok_r ? 1 : 0,
            ok_p1 ? 1 : 0,
            ok_r1 ? 1 : 0);
        Logger::instance().info("Overlay", msg);
    } else {
        Logger::instance().error("Overlay", "Failed to patch DXGI SwapChain vtable.");
    }

    // Also hook ID3D12CommandQueue::ExecuteCommandLists (vtable slot 10) for DX12 games
    if (HMODULE d3d12_mod = LoadLibraryW(L"d3d12.dll")) {
        auto d3d12_create = reinterpret_cast<D3D12CreateDeviceFn>(GetProcAddress(d3d12_mod, "D3D12CreateDevice"));
        if (d3d12_create) {
            ID3D12Device* tmp_dev = nullptr;
            if (SUCCEEDED(d3d12_create(nullptr, D3D_FEATURE_LEVEL_11_0, __uuidof(ID3D12Device), reinterpret_cast<void**>(&tmp_dev))) && tmp_dev) {
                D3D12_COMMAND_QUEUE_DESC qd{};
                qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
                ID3D12CommandQueue* tmp_q = nullptr;
                if (SUCCEEDED(tmp_dev->CreateCommandQueue(&qd, __uuidof(ID3D12CommandQueue), reinterpret_cast<void**>(&tmp_q))) && tmp_q) {
                    void** q_vtable = *reinterpret_cast<void***>(tmp_q);
                    g_cmdqueue_vtable = q_vtable;
                    bool ok_q = patch_vtable_slot(
                        q_vtable, 10, reinterpret_cast<void*>(&execute_command_lists_detour),
                        reinterpret_cast<void**>(&g_orig_execute_cmd_lists));
                    Logger::instance().info("Overlay", ok_q ? "D3D12 ExecuteCommandLists (slot 10) hooked." : "Failed to hook D3D12 ExecuteCommandLists.");
                    tmp_q->Release();
                }
                tmp_dev->Release();
            }
        }
    }

    return initialized_;
}

void OverlayManager::shutdown() {
    if (WNDPROC orig = g_dx.orig_wndproc.exchange(nullptr, std::memory_order_acq_rel)) {
        if (g_dx.hwnd) {
            SetWindowLongPtrW(g_dx.hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(orig));
            g_dx.hwnd = nullptr;
        }
    }

    if (g_cmdqueue_vtable && g_orig_execute_cmd_lists) {
        patch_vtable_slot(g_cmdqueue_vtable, 10, reinterpret_cast<void*>(g_orig_execute_cmd_lists), nullptr);
        g_orig_execute_cmd_lists = nullptr;
        g_cmdqueue_vtable = nullptr;
    }
    g_captured_d3d12_queue.store(nullptr, std::memory_order_release);

    if (g_swapchain_vtable) {
        if (g_orig_present) {
            patch_vtable_slot(g_swapchain_vtable, 8, reinterpret_cast<void*>(g_orig_present), nullptr);
            g_orig_present = nullptr;
        }
        if (g_orig_resize) {
            patch_vtable_slot(g_swapchain_vtable, 13, reinterpret_cast<void*>(g_orig_resize), nullptr);
            g_orig_resize = nullptr;
        }
        if (g_orig_resize1) {
            patch_vtable_slot(g_swapchain_vtable, 39, reinterpret_cast<void*>(g_orig_resize1), nullptr);
            g_orig_resize1 = nullptr;
        }
        if (g_orig_present1) {
            patch_vtable_slot(g_swapchain_vtable, 22, reinterpret_cast<void*>(g_orig_present1), nullptr);
            g_orig_present1 = nullptr;
        }
        g_swapchain_vtable = nullptr;
    }

    release_pipeline();

    std::lock_guard<std::mutex> lock(data_mutex_);
    initialized_ = false;
}

void OverlayManager::register_mod(
    std::string_view id,
    std::string_view name,
    std::string_view version,
    std::string_view author) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    mods_.push_back(OverlayModEntry{
        std::string(id),
        std::string(name),
        std::string(version),
        std::string(author)
    });
}

void OverlayManager::set_status(std::string_view status_text) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    status_text_ = std::string(status_text);
}

void OverlayManager::set_umg_dump_path(const std::filesystem::path& path) {
    std::lock_guard<std::mutex> lock(g_umg_dump_mutex);
    g_umg_dump_path = path;
}

void OverlayManager::maybe_run_umg_dump_on_game_thread(void* uobject, void* ufunction) {
    if (g_umg_dump_manual_requested.exchange(false, std::memory_order_acq_rel)) {
        g_umg_dump_done.store(true, std::memory_order_release);
        run_umg_discovery_dump();
        return;
    }

    if (g_umg_dump_done.load(std::memory_order_relaxed)) {
        return;
    }

    if (!is_valid_user_ptr(uobject) || !is_valid_user_ptr(ufunction)) {
        return;
    }

    auto& ue = UE5Context::instance();
    char fn_buf[128]{};
    if (!seh_get_object_name(ue, static_cast<const UObject*>(ufunction), fn_buf, sizeof(fn_buf))) {
        return;
    }
    if (std::string_view(fn_buf) != "Construct") {
        return;
    }

    char obj_buf[512]{};
    if (!seh_get_object_full_name(ue, static_cast<const UObject*>(uobject), obj_buf, sizeof(obj_buf))) {
        return;
    }
    if (contains_ci(obj_buf, "MainMenu") || contains_ci(obj_buf, "Menu") || contains_ci(obj_buf, "Title")) {
        if (!g_umg_dump_done.exchange(true, std::memory_order_acq_rel)) {
            Logger::instance().info("UMG", std::string("Menu/Title Construct detected: ") + obj_buf);
            run_umg_discovery_dump();
        }
    }
}

void OverlayManager::toggle_panel() {
    std::lock_guard<std::mutex> lock(data_mutex_);
    panel_open_ = !panel_open_;
}

bool OverlayManager::is_panel_open() const {
    std::lock_guard<std::mutex> lock(data_mutex_);
    return panel_open_;
}

std::vector<OverlayModEntry> OverlayManager::mods() const {
    std::lock_guard<std::mutex> lock(data_mutex_);
    return mods_;
}

std::string OverlayManager::status() const {
    std::lock_guard<std::mutex> lock(data_mutex_);
    const int32_t obj_count = UE5Context::instance().get_object_count();
    if (obj_count > 0 && status_text_.find("GObjects: 0") != std::string::npos) {
        std::string updated = status_text_;
        const auto pos = updated.find("GObjects: 0");
        updated.replace(pos, 11, "GObjects: " + std::to_string(obj_count));
        return updated;
    }
    return status_text_;
}

void OverlayManager::register_bool_setting(
    std::string_view mod_id,
    std::string_view key,
    std::string_view label,
    bool default_value,
    LhModBoolChangedCallback on_changed,
    void* user_data) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    for (auto& s : settings_) {
        if (s.mod_id == mod_id && s.key == key) {
            s.kind = ModSettingKind::Bool;
            s.label = std::string(label);
            s.bool_value = default_value;
            s.default_bool = default_value;
            s.on_bool_changed = on_changed;
            s.user_data = user_data;
            return;
        }
    }
    ModSettingEntry e;
    e.kind = ModSettingKind::Bool;
    e.mod_id = std::string(mod_id);
    e.key = std::string(key);
    e.label = std::string(label);
    e.bool_value = default_value;
    e.default_bool = default_value;
    e.on_bool_changed = on_changed;
    e.user_data = user_data;
    settings_.push_back(std::move(e));
}

void OverlayManager::register_float_setting(
    std::string_view mod_id,
    std::string_view key,
    std::string_view label,
    float default_value,
    float min_value,
    float max_value,
    float step,
    LhModFloatChangedCallback on_changed,
    void* user_data) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    for (auto& s : settings_) {
        if (s.mod_id == mod_id && s.key == key) {
            s.kind = ModSettingKind::Float;
            s.label = std::string(label);
            s.float_value = default_value;
            s.default_float = default_value;
            s.min_value = min_value;
            s.max_value = max_value;
            s.step = step;
            s.on_float_changed = on_changed;
            s.user_data = user_data;
            return;
        }
    }
    ModSettingEntry e;
    e.kind = ModSettingKind::Float;
    e.mod_id = std::string(mod_id);
    e.key = std::string(key);
    e.label = std::string(label);
    e.float_value = default_value;
    e.default_float = default_value;
    e.min_value = min_value;
    e.max_value = max_value;
    e.step = step;
    e.on_float_changed = on_changed;
    e.user_data = user_data;
    settings_.push_back(std::move(e));
}

std::vector<ModSettingEntry> OverlayManager::settings_for_mod(std::string_view mod_id) const {
    std::lock_guard<std::mutex> lock(data_mutex_);
    std::vector<ModSettingEntry> out;
    for (const auto& s : settings_) {
        if (s.mod_id == mod_id) {
            out.push_back(s);
        }
    }
    return out;
}

void OverlayManager::update_bool_setting(std::string_view mod_id, std::string_view key, bool new_value) {
    LhModBoolChangedCallback cb = nullptr;
    void* ud = nullptr;
    std::string mod_str(mod_id);
    std::string key_str(key);
    {
        std::lock_guard<std::mutex> lock(data_mutex_);
        for (auto& s : settings_) {
            if (s.mod_id == mod_id && s.key == key && s.kind == ModSettingKind::Bool) {
                s.bool_value = new_value;
                cb = s.on_bool_changed;
                ud = s.user_data;
                break;
            }
        }
    }
    if (cb) {
        cb(mod_str.c_str(), key_str.c_str(), new_value ? 1 : 0, ud);
    }
}

void OverlayManager::update_float_setting(std::string_view mod_id, std::string_view key, float new_value) {
    LhModFloatChangedCallback cb = nullptr;
    void* ud = nullptr;
    std::string mod_str(mod_id);
    std::string key_str(key);
    {
        std::lock_guard<std::mutex> lock(data_mutex_);
        for (auto& s : settings_) {
            if (s.mod_id == mod_id && s.key == key && s.kind == ModSettingKind::Float) {
                s.float_value = new_value;
                cb = s.on_float_changed;
                ud = s.user_data;
                break;
            }
        }
    }
    if (cb) {
        cb(mod_str.c_str(), key_str.c_str(), new_value, ud);
    }
}

void OverlayManager::register_string_setting(
    std::string_view mod_id,
    std::string_view key,
    std::string_view label,
    std::string_view default_value,
    bool is_password,
    LhModStringChangedCallback on_changed,
    void* user_data) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    for (auto& s : settings_) {
        if (s.mod_id == mod_id && s.key == key) {
            s.kind = ModSettingKind::String;
            s.label = std::string(label);
            s.string_value = std::string(default_value);
            s.default_string = std::string(default_value);
            s.is_password = is_password;
            s.on_string_changed = on_changed;
            s.user_data = user_data;
            return;
        }
    }
    ModSettingEntry e;
    e.kind = ModSettingKind::String;
    e.mod_id = std::string(mod_id);
    e.key = std::string(key);
    e.label = std::string(label);
    e.string_value = std::string(default_value);
    e.default_string = std::string(default_value);
    e.is_password = is_password;
    e.on_string_changed = on_changed;
    e.user_data = user_data;
    settings_.push_back(std::move(e));
}

void OverlayManager::register_dropdown_setting(
    std::string_view mod_id,
    std::string_view key,
    std::string_view label,
    std::string_view options_pipe_delimited,
    int32_t default_index,
    LhModDropdownChangedCallback on_changed,
    void* user_data) {
    std::vector<std::string> opts;
    size_t start = 0;
    while (start <= options_pipe_delimited.size()) {
        size_t pos = options_pipe_delimited.find('|', start);
        if (pos == std::string_view::npos) {
            opts.emplace_back(options_pipe_delimited.substr(start));
            break;
        }
        opts.emplace_back(options_pipe_delimited.substr(start, pos - start));
        start = pos + 1;
    }
    int32_t clamped = 0;
    if (!opts.empty()) {
        clamped = (std::max)(0, (std::min)(default_index, static_cast<int32_t>(opts.size()) - 1));
    }

    std::lock_guard<std::mutex> lock(data_mutex_);
    for (auto& s : settings_) {
        if (s.mod_id == mod_id && s.key == key) {
            s.kind = ModSettingKind::Dropdown;
            s.label = std::string(label);
            s.options = std::move(opts);
            s.selected_index = clamped;
            s.default_index = clamped;
            s.on_dropdown_changed = on_changed;
            s.user_data = user_data;
            return;
        }
    }
    ModSettingEntry e;
    e.kind = ModSettingKind::Dropdown;
    e.mod_id = std::string(mod_id);
    e.key = std::string(key);
    e.label = std::string(label);
    e.options = std::move(opts);
    e.selected_index = clamped;
    e.default_index = clamped;
    e.on_dropdown_changed = on_changed;
    e.user_data = user_data;
    settings_.push_back(std::move(e));
}

void OverlayManager::update_string_setting(std::string_view mod_id, std::string_view key, std::string_view new_value) {
    LhModStringChangedCallback cb = nullptr;
    void* ud = nullptr;
    std::string mod_str(mod_id);
    std::string key_str(key);
    std::string val_str(new_value);
    {
        std::lock_guard<std::mutex> lock(data_mutex_);
        for (auto& s : settings_) {
            if (s.mod_id == mod_id && s.key == key && s.kind == ModSettingKind::String) {
                s.string_value = val_str;
                cb = s.on_string_changed;
                ud = s.user_data;
                break;
            }
        }
    }
    if (cb) {
        cb(mod_str.c_str(), key_str.c_str(), val_str.c_str(), ud);
    }
}

void OverlayManager::update_dropdown_setting(std::string_view mod_id, std::string_view key, int32_t new_index) {
    LhModDropdownChangedCallback cb = nullptr;
    void* ud = nullptr;
    std::string mod_str(mod_id);
    std::string key_str(key);
    std::string opt_str;
    int32_t final_idx = 0;
    {
        std::lock_guard<std::mutex> lock(data_mutex_);
        for (auto& s : settings_) {
            if (s.mod_id == mod_id && s.key == key && s.kind == ModSettingKind::Dropdown) {
                if (!s.options.empty()) {
                    const int32_t n = static_cast<int32_t>(s.options.size());
                    final_idx = ((new_index % n) + n) % n;
                    s.selected_index = final_idx;
                    opt_str = s.options[static_cast<size_t>(final_idx)];
                }
                cb = s.on_dropdown_changed;
                ud = s.user_data;
                break;
            }
        }
    }
    if (cb) {
        cb(mod_str.c_str(), key_str.c_str(), final_idx, opt_str.c_str(), ud);
    }
}

void OverlayManager::reset_mod_settings_to_defaults(std::string_view mod_id) {
    std::vector<ModSettingEntry> snapshot;
    {
        std::lock_guard<std::mutex> lock(data_mutex_);
        for (auto& s : settings_) {
            if (s.mod_id != mod_id) continue;
            switch (s.kind) {
                case ModSettingKind::Bool:
                    s.bool_value = s.default_bool;
                    break;
                case ModSettingKind::Float:
                    s.float_value = s.default_float;
                    break;
                case ModSettingKind::String:
                    s.string_value = s.default_string;
                    break;
                case ModSettingKind::Dropdown:
                    s.selected_index = s.default_index;
                    break;
            }
            snapshot.push_back(s);
        }
    }

    for (const auto& s : snapshot) {
        switch (s.kind) {
            case ModSettingKind::Bool:
                if (s.on_bool_changed) {
                    s.on_bool_changed(s.mod_id.c_str(), s.key.c_str(), s.bool_value ? 1 : 0, s.user_data);
                }
                break;
            case ModSettingKind::Float:
                if (s.on_float_changed) {
                    s.on_float_changed(s.mod_id.c_str(), s.key.c_str(), s.float_value, s.user_data);
                }
                break;
            case ModSettingKind::String:
                if (s.on_string_changed) {
                    s.on_string_changed(s.mod_id.c_str(), s.key.c_str(), s.string_value.c_str(), s.user_data);
                }
                break;
            case ModSettingKind::Dropdown:
                if (s.on_dropdown_changed) {
                    const char* opt = (s.selected_index >= 0 && static_cast<size_t>(s.selected_index) < s.options.size())
                        ? s.options[static_cast<size_t>(s.selected_index)].c_str()
                        : "";
                    s.on_dropdown_changed(s.mod_id.c_str(), s.key.c_str(), s.selected_index, opt, s.user_data);
                }
                break;
        }
    }
}

void OverlayManager::register_diagnostic(
    std::string_view id,
    std::string_view name,
    std::string_view version,
    std::string_view status,
    std::string_view error_message) {
    std::lock_guard<std::mutex> lock(data_mutex_);
    for (auto& d : diagnostics_) {
        if (d.id == id) {
            d.name = std::string(name);
            d.version = std::string(version);
            d.status = std::string(status);
            d.error_message = std::string(error_message);
            return;
        }
    }
    diagnostics_.push_back(ModDiagnosticEntry{
        std::string(id),
        std::string(name),
        std::string(version),
        std::string(status),
        std::string(error_message)
    });
}

std::vector<ModDiagnosticEntry> OverlayManager::diagnostics() const {
    std::lock_guard<std::mutex> lock(data_mutex_);
    return diagnostics_;
}

} // namespace longhouse
