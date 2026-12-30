// Stands in for a video-call app. Loads the camera component directly, so it needs no installation.
// camera-app.exe <iPadCamera.dll | windows> <1 front | 2 back> <width> <seconds> [last-frame.nv12]
// "windows" opens the installed camera through Windows' camera service instead.
#define WINVER 0x0A00
#define _WIN32_WINNT 0x0A00
#include <initguid.h>
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <cstdio>
#include <algorithm>
#include <vector>
#include <string>
#define CHECK(x) do { HRESULT h_ = (x); if (FAILED(h_)) { printf("%s failed: %08lx\n", #x, (unsigned long)h_); return 1; } } while (0)

static double now() { LARGE_INTEGER f, t; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&t); return t.QuadPart * 1000.0 / f.QuadPart; }

int wmain(int argc, wchar_t **argv) {
    if (argc < 5) return 2;
    int camera = _wtoi(argv[2]); UINT32 width = _wtoi(argv[3]); double seconds = _wtof(argv[4]);
    CHECK(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
    CHECK(MFStartup(MF_VERSION));
    IMFActivate *activate = nullptr;
    if (!wcscmp(argv[1], L"windows")) {
        IMFAttributes *a; CHECK(MFCreateAttributes(&a, 1));
        CHECK(a->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID));
        IMFActivate **list; UINT32 n = 0; CHECK(MFEnumDeviceSources(a, &list, &n));
        for (UINT32 i = 0; i < n; i++) {
            WCHAR *name; UINT32 l; CHECK(list[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, &l));
            printf("camera: %ls\n", name);
            if (wcsstr(name, camera == 1 ? L"iPad Front" : L"iPad Back")) activate = list[i];
        }
        if (!activate) { printf("not listed\n"); return 1; }
    } else {
        HMODULE dll = LoadLibraryW(argv[1]); if (!dll) { printf("cannot load: %lu\n", GetLastError()); return 1; }
        auto get = (HRESULT(WINAPI *)(REFCLSID, REFIID, void **))(void *)GetProcAddress(dll, "DllGetClassObject");
        GUID id = {0xa1e2d7b4, 0x6c1f, 0x4b52, {0x9e, 0x0b, 0x3d, 0x5a, 0x7c, 0x90, 0xf0, (BYTE)camera}};
        IClassFactory *f; CHECK(get(id, IID_IClassFactory, (void **)&f));
        CHECK(f->CreateInstance(nullptr, __uuidof(IMFActivate), (void **)&activate));
        f->Release();
    }
    double opened = now();
    IMFMediaSource *source; CHECK(activate->ActivateObject(__uuidof(IMFMediaSource), (void **)&source));
    IMFSourceReader *reader; CHECK(MFCreateSourceReaderFromMediaSource(source, nullptr, &reader));
    IMFMediaType *type = nullptr; UINT32 w = 0, h = 0;
    for (DWORD i = 0; SUCCEEDED(reader->GetNativeMediaType(0, i, &type)); i++) {
        MFGetAttributeSize(type, MF_MT_FRAME_SIZE, &w, &h);
        if (w == width) break;
        type->Release(); type = nullptr;
    }
    if (!type) { printf("no %u-wide format\n", width); return 1; }
    CHECK(reader->SetCurrentMediaType(0, nullptr, type));
    std::vector<double> gaps; std::vector<BYTE> last; double first = 0, prev = 0; int pictures = 0, blanks = 0;
    while (now() - opened < seconds * 1000) {
        DWORD flags; LONGLONG at; IMFSample *s = nullptr;
        CHECK(reader->ReadSample(0, 0, nullptr, &flags, &at, &s));
        if (!s) continue;
        IMFMediaBuffer *b; CHECK(s->ConvertToContiguousBuffer(&b));
        BYTE *p; DWORD n; CHECK(b->Lock(&p, nullptr, &n));
        bool blank = p[0] == 24 && p[w * h / 2 + w / 2] == 24 && p[w * h - 1] == 24;
        if (blank) blanks++;
        else {
            double t = now();
            if (!first) first = t; else gaps.push_back(t - prev);
            prev = t; pictures++; last.assign(p, p + n);
        }
        b->Unlock(); b->Release(); s->Release();
    }
    std::sort(gaps.begin(), gaps.end());
    printf("%ux%u: %d pictures (%.1f per second), first after %.0f ms, gap median %.0f p95 %.0f max %.0f ms, %d blank\n", w, h, pictures,
           gaps.empty() ? 0 : 1000 * gaps.size() / (prev - first), first ? first - opened : -1, gaps.empty() ? 0 : gaps[gaps.size() / 2],
           gaps.empty() ? 0 : gaps[size_t(gaps.size() * .95)], gaps.empty() ? 0 : gaps.back(), blanks);
    if (argc > 5) { FILE *f = _wfopen(argv[5], L"wb"); fwrite(last.data(), 1, last.size(), f); fclose(f); }
    reader->Release(); source->Shutdown(); source->Release(); activate->ShutdownObject(); activate->Release();
    MFShutdown();
    printf("closed cleanly\n");
    return 0;
}
