// The Windows side of the iPad cameras: a Media Foundation source that Windows' camera service
// loads when an app opens "iPad Front" or "iPad Back".
//
// It does as little as possible, because it runs inside a system service: it connects to a named pipe
// served by iPadDisplay.exe, which takes that as "someone wants this camera", and hands on the NV12
// pictures it receives. Closing the pipe turns the iPad's camera off again.
#define WINVER 0x0A00
#define _WIN32_WINNT 0x0A00
#include <initguid.h>
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <ks.h>
#include <ksproxy.h>
#include <ksmedia.h>
#include <propvarutil.h>
#include <atomic>
#include <deque>
#include <mutex>
#include <new>
#include <vector>

// Attributes of recent SDKs, spelled out so that any compiler's headers will do.
static const GUID kStreamCategory = {0x2939e7b8, 0xa62e, 0x4579, {0xb6, 0x74, 0xd4, 0x07, 0x3d, 0xfa, 0xbb, 0xba}};
static const GUID kStreamId = {0x11bd5120, 0xd124, 0x446b, {0x88, 0xe6, 0x17, 0x06, 0x02, 0x57, 0xff, 0xf9}};
static const GUID kFrameServerShared = {0x1cb378e9, 0xb279, 0x41d4, {0xaf, 0x97, 0x34, 0xa2, 0x43, 0xe6, 0x83, 0x20}};
static const GUID kFrameSourceTypes = {0x17145fd1, 0x1b2b, 0x423c, {0x80, 0x01, 0x2b, 0x68, 0x33, 0xed, 0x35, 0x88}};
static const GUID kKsControl = {0x28f54685, 0x06fd, 0x11d2, {0xb2, 0x7a, 0x00, 0xa0, 0xc9, 0x22, 0x31, 0x96}};
static const GUID kPinCapture = {0xfb6c4281, 0x0353, 0x11d1, {0x90, 0x5f, 0x00, 0x00, 0xc0, 0xcc, 0x16, 0xba}};

#ifndef __IMFMediaStream2_INTERFACE_DEFINED__
MIDL_INTERFACE("C5BC37D6-75C7-46A1-A132-81B5F723C20F") IMFMediaStream2 : public IMFMediaStream {
public:
    virtual HRESULT STDMETHODCALLTYPE SetStreamState(MF_STREAM_STATE value) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetStreamState(MF_STREAM_STATE *value) = 0;
};
#ifdef __CRT_UUID_DECL
__CRT_UUID_DECL(IMFMediaStream2, 0xc5bc37d6, 0x75c7, 0x46a1, 0xa1, 0x32, 0x81, 0xb5, 0xf7, 0x23, 0xc2, 0x0f)
#endif
#endif

// {A1E2D7B4-6C1F-4B52-9E0B-3D5A7C90F0x1}: 1 = front, 2 = back
static const GUID kCamera[2] = {
    {0xa1e2d7b4, 0x6c1f, 0x4b52, {0x9e, 0x0b, 0x3d, 0x5a, 0x7c, 0x90, 0xf0, 0x01}},
    {0xa1e2d7b4, 0x6c1f, 0x4b52, {0x9e, 0x0b, 0x3d, 0x5a, 0x7c, 0x90, 0xf0, 0x02}}};

static std::atomic<long> g_objects;

struct Size { UINT32 w, h; };

#define TRY(x) do { HRESULT hr_ = (x); if (FAILED(hr_)) return hr_; } while (0)

template <class T> class Com {
public:
    T *p = nullptr;
    ~Com() { reset(); }
    void reset() { if (p) { T *t = p; p = nullptr; t->Release(); } }
    T *operator->() const { return p; }
    T **out() { reset(); return &p; }
    void set(T *n) { if (n) n->AddRef(); reset(); p = n; }
    explicit operator bool() const { return p != nullptr; }
};

/// Reads pictures from iPadDisplay.exe on its own thread.
class Feed {
public:
    // what the PC app writes before each picture
    struct Header { UINT32 magic, width, height, bytes; };
    static const UINT32 kMagic = 0x43445049; // "IPDC"

    using Deliver = void (*)(void *context);

    void start(int camera, Size size, Deliver deliver, void *context) {
        stop();
        _camera = camera; _size = size; _deliver = deliver; _context = context;
        _stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        _io = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        _latest.assign(bytes(), 0);
        blank(_latest);
        _fresh = false;
        _thread = CreateThread(nullptr, 0, [](void *me) -> DWORD { static_cast<Feed *>(me)->run(); return 0; }, this, 0, nullptr);
    }

    void stop() {
        if (_thread) {
            SetEvent(_stop);
            WaitForSingleObject(_thread, INFINITE);
            CloseHandle(_thread);
        }
        if (_stop) CloseHandle(_stop);
        if (_io) CloseHandle(_io);
        _thread = _stop = _io = nullptr;
    }

    ~Feed() { stop(); }

    size_t bytes() const { return size_t(_size.w) * _size.h * 3 / 2; }
    Size size() const { return _size; }

    /// Copies the newest picture. `onlyFresh`: fail if it was handed out before.
    bool take(BYTE *to, LONG stride, bool onlyFresh) {
        std::lock_guard<std::mutex> l(_lock);
        if (onlyFresh && !_fresh) return false;
        _fresh = false;
        const BYTE *from = _latest.data();
        for (UINT32 y = 0; y < _size.h * 3 / 2; y++) memcpy(to + LONG_PTR(stride) * y, from + size_t(_size.w) * y, _size.w);
        return true;
    }

private:
    void blank(std::vector<BYTE> &v) {
        memset(v.data(), 24, size_t(_size.w) * _size.h);
        memset(v.data() + size_t(_size.w) * _size.h, 128, size_t(_size.w) * _size.h / 2);
    }

    bool transfer(HANDLE pipe, void *data, DWORD n, bool write) {
        BYTE *p = static_cast<BYTE *>(data);
        while (n) {
            OVERLAPPED o = {};
            o.hEvent = _io;
            ResetEvent(_io);
            BOOL ok = write ? WriteFile(pipe, p, n, nullptr, &o) : ReadFile(pipe, p, n, nullptr, &o);
            if (!ok && GetLastError() != ERROR_IO_PENDING) return false;
            HANDLE both[2] = {_stop, _io};
            for (;;) {
                DWORD w = WaitForMultipleObjects(2, both, FALSE, 200);
                if (w == WAIT_OBJECT_0 + 1) break;
                if (w == WAIT_OBJECT_0) { CancelIoEx(pipe, &o); DWORD d; GetOverlappedResult(pipe, &o, &d, TRUE); return false; }
                _deliver(_context); // nothing new for a while: keep the app fed with the last picture
            }
            DWORD done = 0;
            if (!GetOverlappedResult(pipe, &o, &done, FALSE) || !done) return false;
            p += done; n -= done;
        }
        return true;
    }

    void run() {
        wchar_t name[64];
        wsprintfW(name, L"\\\\.\\pipe\\iPadDisplay.camera.%d", _camera);
        std::vector<BYTE> next(bytes());
        while (WaitForSingleObject(_stop, 0) == WAIT_TIMEOUT) {
            // SECURITY_IDENTIFICATION: whoever owns the pipe must not act with this service's rights.
            HANDLE pipe = CreateFileW(name, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                                      FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
            if (pipe != INVALID_HANDLE_VALUE) {
                UINT32 want[2] = {_size.w, _size.h};
                bool ok = transfer(pipe, want, sizeof want, true);
                while (ok) {
                    Header h;
                    ok = transfer(pipe, &h, sizeof h, false) && h.magic == kMagic && h.width == _size.w &&
                         h.height == _size.h && h.bytes == next.size() && transfer(pipe, next.data(), h.bytes, false);
                    if (!ok) break;
                    { std::lock_guard<std::mutex> l(_lock); _latest.swap(next); _fresh = true; }
                    _deliver(_context);
                }
                CloseHandle(pipe);
                std::lock_guard<std::mutex> l(_lock);
                blank(_latest); // do not leave a frozen face on screen
            }
            _deliver(_context);
            WaitForSingleObject(_stop, 200);
        }
    }

    int _camera = 0;
    Size _size = {};
    Deliver _deliver = nullptr;
    void *_context = nullptr;
    HANDLE _thread = nullptr, _stop = nullptr, _io = nullptr;
    std::mutex _lock;
    std::vector<BYTE> _latest;
    bool _fresh = false;
};

class Source;

class Stream final : public IMFMediaStream2 {
public:
    Stream(Source *source, int camera);
    HRESULT init();
    HRESULT start(IMFMediaType *type);
    HRESULT stop();
    void shutdown();
    IMFAttributes *attributes() { return _attributes.p; }

    STDMETHODIMP QueryInterface(REFIID id, void **out) override;
    STDMETHODIMP_(ULONG) AddRef() override;
    STDMETHODIMP_(ULONG) Release() override;

    STDMETHODIMP GetEvent(DWORD f, IMFMediaEvent **e) override { auto q = queue(); return q ? q->GetEvent(f, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback *c, IUnknown *s) override { auto q = queue(); return q ? q->BeginGetEvent(c, s) : MF_E_SHUTDOWN; }
    STDMETHODIMP EndGetEvent(IMFAsyncResult *r, IMFMediaEvent **e) override { auto q = queue(); return q ? q->EndGetEvent(r, e) : MF_E_SHUTDOWN; }
    STDMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT h, const PROPVARIANT *v) override { auto q = queue(); return q ? q->QueueEventParamVar(t, g, h, v) : MF_E_SHUTDOWN; }

    STDMETHODIMP GetMediaSource(IMFMediaSource **out) override;
    STDMETHODIMP GetStreamDescriptor(IMFStreamDescriptor **out) override {
        if (!out) return E_POINTER;
        if (_down) return MF_E_SHUTDOWN;
        (*out = _descriptor.p)->AddRef();
        return S_OK;
    }
    STDMETHODIMP RequestSample(IUnknown *token) override;
    STDMETHODIMP SetStreamState(MF_STREAM_STATE s) override {
        if (_down) return MF_E_SHUTDOWN;
        if (s == _state) return S_OK;
        if (s == MF_STREAM_STATE_RUNNING) return start(nullptr);
        if (s == MF_STREAM_STATE_STOPPED) return stop();
        return MF_E_INVALID_STATE_TRANSITION;
    }
    STDMETHODIMP GetStreamState(MF_STREAM_STATE *s) override { if (!s) return E_POINTER; *s = _state; return S_OK; }

private:
    // The queue lives as long as the stream; after shutdown it answers every call with MF_E_SHUTDOWN itself.
    IMFMediaEventQueue *queue() { return _queue.p; }
    void deliver();
    HRESULT send(IUnknown *token, bool onlyFresh, bool *sent);

    Source *_source; // owns this object
    int _camera;
    Com<IMFMediaEventQueue> _queue;
    Com<IMFStreamDescriptor> _descriptor;
    Com<IMFAttributes> _attributes;
    Feed _feed;
    std::mutex _lock; // requests
    std::deque<IUnknown *> _requests;
    ULONGLONG _lastSent = 0;
    std::atomic<MF_STREAM_STATE> _state{MF_STREAM_STATE_STOPPED};
    std::atomic<bool> _down{false};
    Size _size = {1280, 720};
};

class Source final : public IMFMediaSourceEx, public IMFGetService, public IKsControl {
public:
    explicit Source(int camera) : _stream(this, camera) { g_objects++; }
    ~Source() { _stream.shutdown(); g_objects--; }

    HRESULT init(IMFAttributes *from) {
        TRY(MFCreateAttributes(&_attributes.p, 8));
        if (from) TRY(from->CopyAllItems(_attributes.p));
        TRY(MFCreateEventQueue(&_queue.p));
        TRY(_stream.init());
        Com<IMFStreamDescriptor> d;
        TRY(_stream.GetStreamDescriptor(&d.p));
        TRY(MFCreatePresentationDescriptor(1, &d.p, &_presentation.p));
        return _presentation->SelectStream(0);
    }

    STDMETHODIMP QueryInterface(REFIID id, void **out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (id == __uuidof(IUnknown) || id == __uuidof(IMFMediaEventGenerator) || id == __uuidof(IMFMediaSource) || id == __uuidof(IMFMediaSourceEx))
            *out = static_cast<IMFMediaSourceEx *>(this);
        else if (id == __uuidof(IMFGetService)) *out = static_cast<IMFGetService *>(this);
        else if (id == kKsControl) *out = static_cast<IKsControl *>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++_refs; }
    STDMETHODIMP_(ULONG) Release() override { ULONG n = --_refs; if (!n) delete this; return n; }

    STDMETHODIMP GetEvent(DWORD f, IMFMediaEvent **e) override { return _queue->GetEvent(f, e); }
    STDMETHODIMP BeginGetEvent(IMFAsyncCallback *c, IUnknown *s) override { return _queue->BeginGetEvent(c, s); }
    STDMETHODIMP EndGetEvent(IMFAsyncResult *r, IMFMediaEvent **e) override { return _queue->EndGetEvent(r, e); }
    STDMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT h, const PROPVARIANT *v) override { return _queue->QueueEventParamVar(t, g, h, v); }

    STDMETHODIMP GetCharacteristics(DWORD *c) override { if (!c) return E_POINTER; if (_down) return MF_E_SHUTDOWN; *c = MFMEDIASOURCE_IS_LIVE; return S_OK; }
    STDMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor **out) override {
        if (!out) return E_POINTER;
        if (_down) return MF_E_SHUTDOWN;
        return _presentation->Clone(out);
    }

    STDMETHODIMP Start(IMFPresentationDescriptor *wanted, const GUID *format, const PROPVARIANT *position) override {
        if (!wanted || !position) return E_INVALIDARG;
        if (format && *format != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
        std::lock_guard<std::mutex> l(_lock);
        if (_down) return MF_E_SHUTDOWN;
        BOOL selected = FALSE;
        Com<IMFStreamDescriptor> d;
        TRY(wanted->GetStreamDescriptorByIndex(0, &selected, &d.p));
        PROPVARIANT now;
        InitPropVariantFromInt64(MFGetSystemTime(), &now);
        if (selected) {
            Com<IMFMediaTypeHandler> handler;
            Com<IMFMediaType> type;
            TRY(d->GetMediaTypeHandler(&handler.p));
            TRY(handler->GetCurrentMediaType(&type.p));
            TRY(_queue->QueueEventParamUnk(_started ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, static_cast<IMFMediaStream2 *>(&_stream)));
            _started = true;
            TRY(_stream.start(type.p));
        } else {
            _stream.stop();
        }
        return _queue->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &now);
    }

    STDMETHODIMP Stop() override {
        std::lock_guard<std::mutex> l(_lock);
        if (_down) return MF_E_SHUTDOWN;
        _stream.stop();
        PROPVARIANT now;
        InitPropVariantFromInt64(MFGetSystemTime(), &now);
        return _queue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, &now);
    }
    STDMETHODIMP Pause() override { return MF_E_INVALID_STATE_TRANSITION; }
    STDMETHODIMP Shutdown() override {
        std::lock_guard<std::mutex> l(_lock);
        if (_down.exchange(true)) return MF_E_SHUTDOWN;
        _stream.shutdown();
        _queue->Shutdown();
        return S_OK;
    }

    STDMETHODIMP GetSourceAttributes(IMFAttributes **out) override { if (!out) return E_POINTER; (*out = _attributes.p)->AddRef(); return S_OK; }
    STDMETHODIMP GetStreamAttributes(DWORD id, IMFAttributes **out) override {
        if (!out) return E_POINTER;
        if (id) return MF_E_INVALIDSTREAMNUMBER;
        (*out = _stream.attributes())->AddRef();
        return S_OK;
    }
    STDMETHODIMP SetD3DManager(IUnknown *) override { return S_OK; } // pictures stay in system memory

    STDMETHODIMP GetService(REFGUID, REFIID, void **out) override { if (out) *out = nullptr; return MF_E_UNSUPPORTED_SERVICE; }

    STDMETHODIMP KsProperty(PKSPROPERTY, ULONG, void *, ULONG, ULONG *n) noexcept override { if (n) *n = 0; return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsMethod(PKSMETHOD, ULONG, void *, ULONG, ULONG *n) noexcept override { if (n) *n = 0; return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
    STDMETHODIMP KsEvent(PKSEVENT, ULONG, void *, ULONG, ULONG *n) noexcept override { if (n) *n = 0; return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

private:
    std::atomic<ULONG> _refs{1};
    std::mutex _lock;
    std::atomic<bool> _down{false};
    bool _started = false;
    Com<IMFAttributes> _attributes;
    Com<IMFMediaEventQueue> _queue;
    Com<IMFPresentationDescriptor> _presentation;
    Stream _stream;
};

Stream::Stream(Source *source, int camera) : _source(source), _camera(camera) {}

// The stream is part of its source and shares its lifetime.
STDMETHODIMP_(ULONG) Stream::AddRef() { return _source->AddRef(); }
STDMETHODIMP_(ULONG) Stream::Release() { return _source->Release(); }
STDMETHODIMP Stream::QueryInterface(REFIID id, void **out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (id != __uuidof(IUnknown) && id != __uuidof(IMFMediaEventGenerator) && id != __uuidof(IMFMediaStream) && id != __uuidof(IMFMediaStream2)) return E_NOINTERFACE;
    *out = static_cast<IMFMediaStream2 *>(this);
    AddRef();
    return S_OK;
}

HRESULT Stream::init() {
    TRY(MFCreateAttributes(&_attributes.p, 4));
    TRY(_attributes->SetGUID(kStreamCategory, kPinCapture));
    TRY(_attributes->SetUINT32(kStreamId, 0));
    TRY(_attributes->SetUINT32(kFrameServerShared, 1)); // several apps at once
    TRY(_attributes->SetUINT32(kFrameSourceTypes, 1));  // colour
    TRY(MFCreateEventQueue(&_queue.p));

    static const Size sizes[] = {{1280, 720}, {1920, 1080}}; // the front camera ends at 720p
    DWORD count = _camera == 1 ? 1 : 2;
    Com<IMFMediaType> types[2];
    IMFMediaType *list[2];
    for (DWORD i = 0; i < count; i++) {
        Size s = sizes[i];
        TRY(MFCreateMediaType(&types[i].p));
        IMFMediaType *t = list[i] = types[i].p;
        TRY(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        TRY(t->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12));
        TRY(MFSetAttributeSize(t, MF_MT_FRAME_SIZE, s.w, s.h));
        TRY(MFSetAttributeRatio(t, MF_MT_FRAME_RATE, 30, 1));
        TRY(MFSetAttributeRatio(t, MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        TRY(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        TRY(t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE));
        TRY(t->SetUINT32(MF_MT_DEFAULT_STRIDE, s.w));
        TRY(t->SetUINT32(MF_MT_SAMPLE_SIZE, s.w * s.h * 3 / 2));
        TRY(t->SetUINT32(MF_MT_AVG_BITRATE, s.w * s.h * 12 * 30));
        TRY(t->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709));
        TRY(t->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709));
        TRY(t->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709));
        TRY(t->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235));
    }
    TRY(MFCreateStreamDescriptor(0, count, list, &_descriptor.p));
    Com<IMFMediaTypeHandler> handler;
    TRY(_descriptor->GetMediaTypeHandler(&handler.p));
    return handler->SetCurrentMediaType(list[0]);
}

HRESULT Stream::start(IMFMediaType *type) {
    if (_down) return MF_E_SHUTDOWN;
    if (type) TRY(MFGetAttributeSize(type, MF_MT_FRAME_SIZE, &_size.w, &_size.h));
    if (_state != MF_STREAM_STATE_RUNNING || _size.w != _feed.size().w) {
        _state = MF_STREAM_STATE_STOPPED; // no requests while the picture size changes
        _feed.start(_camera, _size, [](void *me) { static_cast<Stream *>(me)->deliver(); }, this);
    }
    _state = MF_STREAM_STATE_RUNNING;
    return _queue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr);
}

HRESULT Stream::stop() {
    if (_down) return MF_E_SHUTDOWN;
    if (_state == MF_STREAM_STATE_STOPPED) return S_OK;
    _state = MF_STREAM_STATE_STOPPED;
    _feed.stop();
    std::deque<IUnknown *> left;
    { std::lock_guard<std::mutex> l(_lock); left.swap(_requests); }
    for (auto t : left) if (t) t->Release();
    return _queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
}

void Stream::shutdown() {
    if (_down) return;
    if (_queue) stop();
    _down = true;
    if (_queue) _queue->Shutdown();
}

STDMETHODIMP Stream::GetMediaSource(IMFMediaSource **out) {
    if (!out) return E_POINTER;
    if (_down) return MF_E_SHUTDOWN;
    (*out = _source)->AddRef();
    return S_OK;
}

STDMETHODIMP Stream::RequestSample(IUnknown *token) {
    if (_down) return MF_E_SHUTDOWN;
    if (_state != MF_STREAM_STATE_RUNNING) return MF_E_INVALIDREQUEST;
    std::lock_guard<std::mutex> l(_lock);
    // A picture that arrived while nobody was asking goes out at once; otherwise wait for the next.
    bool sent = false;
    if (_requests.empty()) TRY(send(token, true, &sent));
    if (!sent) {
        if (token) token->AddRef();
        _requests.push_back(token);
    }
    return S_OK;
}

/// Feed thread: a new picture has arrived, or none has for a while.
void Stream::deliver() {
    std::lock_guard<std::mutex> l(_lock);
    if (_requests.empty()) return;
    bool sent = false;
    IUnknown *token = _requests.front();
    HRESULT hr = send(token, GetTickCount64() - _lastSent < 180, &sent);
    if (SUCCEEDED(hr) && !sent) return;
    _requests.pop_front();
    if (token) token->Release();
}

HRESULT Stream::send(IUnknown *token, bool onlyFresh, bool *sent) {
    Com<IMFMediaBuffer> buffer;
    Com<IMFSample> sample;
    DWORD bytes = DWORD(_feed.bytes());
    TRY(MFCreateMemoryBuffer(bytes, &buffer.p));
    BYTE *to;
    TRY(buffer->Lock(&to, nullptr, nullptr));
    bool any = _feed.take(to, LONG(_size.w), onlyFresh);
    buffer->Unlock();
    if (!any) return S_OK;
    TRY(buffer->SetCurrentLength(bytes));
    TRY(MFCreateSample(&sample.p));
    TRY(sample->AddBuffer(buffer.p));
    TRY(sample->SetSampleTime(MFGetSystemTime()));
    TRY(sample->SetSampleDuration(333333));
    if (token) TRY(sample->SetUnknown(MFSampleExtension_Token, token));
    TRY(_queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.p));
    _lastSent = GetTickCount64();
    *sent = true;
    return S_OK;
}

/// Windows creates this first and asks it for the source. It is also a plain attribute store.
class Activator final : public IMFActivate {
public:
    explicit Activator(int camera) : _camera(camera) { g_objects++; }
    ~Activator() { g_objects--; }
    HRESULT init() { return MFCreateAttributes(&_a.p, 4); }

    STDMETHODIMP QueryInterface(REFIID id, void **out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (id != __uuidof(IUnknown) && id != __uuidof(IMFAttributes) && id != __uuidof(IMFActivate)) return E_NOINTERFACE;
        *out = static_cast<IMFActivate *>(this);
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++_refs; }
    STDMETHODIMP_(ULONG) Release() override { ULONG n = --_refs; if (!n) delete this; return n; }

    STDMETHODIMP ActivateObject(REFIID id, void **out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (!_source) {
            Source *s = new (std::nothrow) Source(_camera);
            if (!s) return E_OUTOFMEMORY;
            HRESULT hr = s->init(_a.p);
            if (FAILED(hr)) { s->Release(); return hr; }
            _source.p = s;
        }
        return _source->QueryInterface(id, out);
    }
    STDMETHODIMP ShutdownObject() override { if (_source) { _source->Shutdown(); _source.reset(); } return S_OK; }
    STDMETHODIMP DetachObject() override { _source.reset(); return S_OK; }

    // IMFAttributes, passed through
    STDMETHODIMP GetItem(REFGUID k, PROPVARIANT *v) override { return _a->GetItem(k, v); }
    STDMETHODIMP GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE *t) override { return _a->GetItemType(k, t); }
    STDMETHODIMP CompareItem(REFGUID k, REFPROPVARIANT v, BOOL *r) override { return _a->CompareItem(k, v, r); }
    STDMETHODIMP Compare(IMFAttributes *o, MF_ATTRIBUTES_MATCH_TYPE t, BOOL *r) override { return _a->Compare(o, t, r); }
    STDMETHODIMP GetUINT32(REFGUID k, UINT32 *v) override { return _a->GetUINT32(k, v); }
    STDMETHODIMP GetUINT64(REFGUID k, UINT64 *v) override { return _a->GetUINT64(k, v); }
    STDMETHODIMP GetDouble(REFGUID k, double *v) override { return _a->GetDouble(k, v); }
    STDMETHODIMP GetGUID(REFGUID k, GUID *v) override { return _a->GetGUID(k, v); }
    STDMETHODIMP GetStringLength(REFGUID k, UINT32 *n) override { return _a->GetStringLength(k, n); }
    STDMETHODIMP GetString(REFGUID k, LPWSTR s, UINT32 n, UINT32 *l) override { return _a->GetString(k, s, n, l); }
    STDMETHODIMP GetAllocatedString(REFGUID k, LPWSTR *s, UINT32 *l) override { return _a->GetAllocatedString(k, s, l); }
    STDMETHODIMP GetBlobSize(REFGUID k, UINT32 *n) override { return _a->GetBlobSize(k, n); }
    STDMETHODIMP GetBlob(REFGUID k, UINT8 *b, UINT32 n, UINT32 *l) override { return _a->GetBlob(k, b, n, l); }
    STDMETHODIMP GetAllocatedBlob(REFGUID k, UINT8 **b, UINT32 *n) override { return _a->GetAllocatedBlob(k, b, n); }
    STDMETHODIMP GetUnknown(REFGUID k, REFIID i, void **o) override { return _a->GetUnknown(k, i, o); }
    STDMETHODIMP SetItem(REFGUID k, REFPROPVARIANT v) override { return _a->SetItem(k, v); }
    STDMETHODIMP DeleteItem(REFGUID k) override { return _a->DeleteItem(k); }
    STDMETHODIMP DeleteAllItems() override { return _a->DeleteAllItems(); }
    STDMETHODIMP SetUINT32(REFGUID k, UINT32 v) override { return _a->SetUINT32(k, v); }
    STDMETHODIMP SetUINT64(REFGUID k, UINT64 v) override { return _a->SetUINT64(k, v); }
    STDMETHODIMP SetDouble(REFGUID k, double v) override { return _a->SetDouble(k, v); }
    STDMETHODIMP SetGUID(REFGUID k, REFGUID v) override { return _a->SetGUID(k, v); }
    STDMETHODIMP SetString(REFGUID k, LPCWSTR v) override { return _a->SetString(k, v); }
    STDMETHODIMP SetBlob(REFGUID k, const UINT8 *b, UINT32 n) override { return _a->SetBlob(k, b, n); }
    STDMETHODIMP SetUnknown(REFGUID k, IUnknown *u) override { return _a->SetUnknown(k, u); }
    STDMETHODIMP LockStore() override { return _a->LockStore(); }
    STDMETHODIMP UnlockStore() override { return _a->UnlockStore(); }
    STDMETHODIMP GetCount(UINT32 *n) override { return _a->GetCount(n); }
    STDMETHODIMP GetItemByIndex(UINT32 i, GUID *k, PROPVARIANT *v) override { return _a->GetItemByIndex(i, k, v); }
    STDMETHODIMP CopyAllItems(IMFAttributes *d) override { return _a->CopyAllItems(d); }

private:
    std::atomic<ULONG> _refs{1};
    int _camera;
    Com<IMFAttributes> _a;
    Com<Source> _source;
};

class Factory final : public IClassFactory {
public:
    explicit Factory(int camera) : _camera(camera) { g_objects++; }
    ~Factory() { g_objects--; }
    STDMETHODIMP QueryInterface(REFIID id, void **out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (id != __uuidof(IUnknown) && id != __uuidof(IClassFactory)) return E_NOINTERFACE;
        *out = this;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++_refs; }
    STDMETHODIMP_(ULONG) Release() override { ULONG n = --_refs; if (!n) delete this; return n; }
    STDMETHODIMP CreateInstance(IUnknown *outer, REFIID id, void **out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        Activator *a = new (std::nothrow) Activator(_camera);
        if (!a) return E_OUTOFMEMORY;
        HRESULT hr = a->init();
        if (SUCCEEDED(hr)) hr = a->QueryInterface(id, out);
        a->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override { g_objects += lock ? 1 : -1; return S_OK; }

private:
    std::atomic<ULONG> _refs{1};
    int _camera;
};

STDAPI DllGetClassObject(REFCLSID clsid, REFIID id, void **out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    for (int i = 0; i < 2; i++)
        if (clsid == kCamera[i]) {
            Factory *f = new (std::nothrow) Factory(i + 1);
            if (!f) return E_OUTOFMEMORY;
            HRESULT hr = f->QueryInterface(id, out);
            f->Release();
            return hr;
        }
    return CLASS_E_CLASSNOTAVAILABLE;
}

STDAPI DllCanUnloadNow() { return g_objects ? S_FALSE : S_OK; }
