#import "Link.h"
#import <CommonCrypto/CommonCrypto.h>
#import <arpa/inet.h>
#import <stdatomic.h>
#import <ifaddrs.h>
#import <netinet/in.h>
#import <netinet/tcp.h>
#import <sys/socket.h>
#import <unistd.h>

static const uint16_t kPort = 7700;
static const uint8_t kVersion = 1;
static const int32_t kMaxMessage = 32 << 20;

// ---- identity and keys --------------------------------------------------------------------
// A protected file rather than the keychain, which needs entitlements a jailbreak install lacks.

static NSString *StorePath(void) {
    NSString *dir = [NSSearchPathForDirectoriesInDomains(NSApplicationSupportDirectory, NSUserDomainMask, YES).firstObject
        stringByAppendingPathComponent:@"iPadDisplay"];
    [NSFileManager.defaultManager createDirectoryAtPath:dir withIntermediateDirectories:YES attributes:nil error:nil];
    [[NSURL fileURLWithPath:dir] setResourceValue:@YES forKey:NSURLIsExcludedFromBackupKey error:nil];
    return [dir stringByAppendingPathComponent:@"keys.plist"];
}

static NSMutableDictionary *Store(void) {
    return [NSMutableDictionary dictionaryWithContentsOfFile:StorePath()] ?: [NSMutableDictionary new];
}

static void Save(NSDictionary *d) {
    NSData *data = [NSPropertyListSerialization dataWithPropertyList:d format:NSPropertyListBinaryFormat_v1_0 options:0 error:nil];
    [data writeToFile:StorePath() options:NSDataWritingAtomic | NSDataWritingFileProtectionCompleteUntilFirstUserAuthentication error:nil];
}

static NSString *Hex(const uint8_t *p, size_t n) {
    NSMutableString *s = [NSMutableString new];
    for (size_t i = 0; i < n; i++) [s appendFormat:@"%02x", p[i]];
    return s;
}

static NSData *DeviceId(void) {
    @synchronized ([LinkServer class]) {
        NSMutableDictionary *d = Store();
        NSData *known = d[@"device"];
        if (known.length == 16) return known;
        uint8_t b[16];
        arc4random_buf(b, sizeof b);
        d[@"device"] = [NSData dataWithBytes:b length:16];
        Save(d);
        return d[@"device"];
    }
}

static void Derive(const uint8_t *key, const char *label, const uint8_t *nonceD, const uint8_t *nonceH, uint8_t out[32]) {
    CCHmacContext c;
    CCHmacInit(&c, kCCHmacAlgSHA256, key, 32);
    CCHmacUpdate(&c, label, strlen(label));
    CCHmacUpdate(&c, nonceD, 32);
    CCHmacUpdate(&c, nonceH, 32);
    CCHmacFinal(&c, out);
}

static void RecordMac(const uint8_t *key, uint64_t seq, const uint8_t *data, size_t n, uint8_t out[32]) {
    CCHmacContext c;
    CCHmacInit(&c, kCCHmacAlgSHA256, key, 32);
    CCHmacUpdate(&c, &seq, 8); // arm64 is little-endian, as is the protocol
    CCHmacUpdate(&c, data, n);
    CCHmacFinal(&c, out);
}

static BOOL Same(const uint8_t *a, const uint8_t *b, size_t n) {
    uint8_t diff = 0;
    for (size_t i = 0; i < n; i++) diff |= a[i] ^ b[i];
    return diff == 0;
}

// ---- one connection -----------------------------------------------------------------------

@implementation Link {
    int _fd;
    __weak id<LinkDelegate> _delegate;
    int _w, _h;
    dispatch_queue_t _sendQueue;
    BOOL _secure;
    uint8_t _sendKey[32], _recvKey[32], _sendMac[32], _recvMac[32];
    uint64_t _sendSeq, _recvSeq;
    atomic_int _cameraBacklog;
}

- (instancetype)initWithSocket:(int)fd usb:(BOOL)usb delegate:(id<LinkDelegate>)delegate width:(int)w height:(int)h {
    if ((self = [super init])) {
        _fd = fd; _usb = usb; _delegate = delegate; _w = w; _h = h;
        int one = 1, buffer = 1 << 20;
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof one);
        setsockopt(fd, SOL_SOCKET, SO_RCVBUF, &buffer, sizeof buffer);
        struct timeval limit = { .tv_sec = 5 }; // the PC pings every second
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &limit, sizeof limit);
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &limit, sizeof limit);
        _sendQueue = dispatch_queue_create("link.send",
            dispatch_queue_attr_make_with_qos_class(DISPATCH_QUEUE_SERIAL, QOS_CLASS_USER_INTERACTIVE, 0));
        NSThread *t = [[NSThread alloc] initWithTarget:self selector:@selector(run) object:nil];
        t.qualityOfService = NSQualityOfServiceUserInteractive;
        [t start];
    }
    return self;
}

- (void)dealloc { close(_fd); }

/// Unblocks the reader. The descriptor itself is closed only once nobody can still be using it.
- (void)close { shutdown(_fd, SHUT_RDWR); }

- (void)send:(Msg)type bytes:(const void *)bytes length:(size_t)length {
    NSMutableData *plain = [NSMutableData dataWithCapacity:length + 1];
    uint8_t t = type;
    [plain appendBytes:&t length:1];
    if (length) [plain appendBytes:bytes length:length];
    dispatch_async(_sendQueue, ^{ [self write:plain]; });
}

- (int)cameraBacklog { return atomic_load(&_cameraBacklog); }

- (void)sendCameraFrame:(NSData *)frame {
    atomic_fetch_add(&_cameraBacklog, 1);
    [self send:MsgCameraFrame bytes:frame.bytes length:frame.length];
    dispatch_async(_sendQueue, ^{ atomic_fetch_sub(&self->_cameraBacklog, 1); });
}

- (void)write:(NSData *)plain {
    NSMutableData *out = [NSMutableData dataWithLength:4 + 16 + plain.length + 16 + 32];
    uint8_t *p = out.mutableBytes;
    size_t body = plain.length;
    if (_secure) {
        size_t ct = 0;
        arc4random_buf(p + 4, 16);
        CCCrypt(kCCEncrypt, kCCAlgorithmAES, kCCOptionPKCS7Padding, _sendKey, 32, p + 4, plain.bytes, plain.length,
                p + 20, plain.length + 16, &ct);
        RecordMac(_sendMac, _sendSeq++, p + 4, 16 + ct, p + 20 + ct); // only the first 16 bytes are sent
        body = 16 + ct + 16;
    } else {
        memcpy(p + 4, plain.bytes, plain.length);
    }
    int32_t len = (int32_t)body;
    memcpy(p, &len, 4);
    for (size_t at = 0, n = 4 + body; at < n;) {
        ssize_t w = send(_fd, p + at, n - at, 0);
        if (w <= 0) { [self close]; return; }
        at += (size_t)w;
    }
}

- (BOOL)read:(uint8_t *)p length:(size_t)n {
    while (n > 0) {
        ssize_t r = recv(_fd, p, n, MSG_WAITALL);
        if (r <= 0) return NO;
        p += r; n -= (size_t)r;
    }
    return YES;
}

/// Reads one message into a fresh malloc buffer. `offset` skips record framing and the type byte.
- (uint8_t *)receive:(Msg *)type offset:(size_t *)offset length:(size_t *)length max:(int32_t)max {
    int32_t len;
    if (![self read:(uint8_t *)&len length:4] || len < 1 || len > max) return NULL;
    uint8_t *b = malloc((size_t)len);
    if (!b) return NULL;
    size_t at = 0, n = (size_t)len;
    if (![self read:b length:n]) goto bad;
    if (_secure) {
        if (len < 48) goto bad;
        uint8_t mac[32];
        RecordMac(_recvMac, _recvSeq++, b, n - 16, mac);
        if (!Same(mac, b + n - 16, 16)) goto bad;
        size_t out = 0;
        if (CCCrypt(kCCDecrypt, kCCAlgorithmAES, kCCOptionPKCS7Padding, _recvKey, 32, b, b + 16, n - 32,
                    b + 16, n - 32, &out) != kCCSuccess || out < 1) goto bad;
        at = 16; n = out;
    }
    *type = b[at];
    *offset = at + 1;
    *length = n - 1;
    return b;
bad:
    free(b);
    return NULL;
}

- (BOOL)handshake {
    uint8_t hello[57] = { 'I', 'P', 'D', 'D', kVersion };
    uint16_t w = (uint16_t)_w, h = (uint16_t)_h;
    memcpy(hello + 5, &w, 2);
    memcpy(hello + 7, &h, 2);
    [DeviceId() getBytes:hello + 9 length:16];
    uint8_t *nonceD = hello + 25;
    arc4random_buf(nonceD, 32);
    [self send:MsgHello bytes:hello length:sizeof hello];

    Msg type; size_t at, n;
    uint8_t *b = [self receive:&type offset:&at length:&n max:4096];
    if (!b) return NO;
    const uint8_t *p = b + at;
    BOOL ok = NO;
    if (_usb && type == MsgPair && n == 48) {
        // Arrived through the cable of a computer this iPad already trusts: remember its Wi-Fi key.
        @synchronized ([LinkServer class]) {
            NSMutableDictionary *d = Store();
            NSString *host = Hex(p, 16);
            NSData *key = [NSData dataWithBytes:p + 16 length:32];
            if (![d[host] isEqual:key]) { d[host] = key; Save(d); }
        }
        ok = YES;
    } else if (!_usb && type == MsgAuth && n == 80) {
        NSData *key;
        @synchronized ([LinkServer class]) { key = Store()[Hex(p, 16)]; }
        const uint8_t *nonceH = p + 16;
        uint8_t mac[32];
        if (key.length == 32) {
            Derive(key.bytes, "host", nonceD, nonceH, mac);
            if (Same(mac, p + 48, 32)) {
                Derive(key.bytes, "ipad", nonceD, nonceH, mac);
                [self send:MsgAuthOk bytes:mac length:32];
                Derive(key.bytes, "d2h-enc", nonceD, nonceH, _sendKey);
                Derive(key.bytes, "h2d-enc", nonceD, nonceH, _recvKey);
                Derive(key.bytes, "d2h-mac", nonceD, nonceH, _sendMac);
                Derive(key.bytes, "h2d-mac", nonceD, nonceH, _recvMac);
                // Flip only after the proof has left in the clear.
                dispatch_sync(_sendQueue, ^{ self->_secure = YES; });
                ok = YES;
            }
        }
    }
    free(b);
    return ok;
}

- (void)run {
    @autoreleasepool {
        if ([self handshake]) {
            [_delegate linkReady:self];
            for (;;) @autoreleasepool {
                Msg type; size_t at, n;
                uint8_t *b = [self receive:&type offset:&at length:&n max:kMaxMessage];
                if (!b) break;
                if (type == MsgPing) { free(b); [self send:MsgPong bytes:NULL length:0]; continue; }
                [_delegate link:self message:type buffer:b offset:at length:n];
            }
        }
        [self close];
        [_delegate linkClosed:self];
    }
}
@end

// ---- listener -----------------------------------------------------------------------------

@implementation LinkServer {
    __weak id<LinkDelegate> _delegate;
    int _w, _h;
    dispatch_source_t _accept, _query;
}

- (instancetype)initWithDelegate:(id<LinkDelegate>)delegate panelWidth:(int)w height:(int)h {
    if ((self = [super init])) { _delegate = delegate; _w = w; _h = h; }
    return self;
}

static int Bind(int kind) {
    int fd = socket(AF_INET, kind, 0), one = 1;
    if (fd < 0) return -1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
    struct sockaddr_in a = { .sin_len = sizeof a, .sin_family = AF_INET, .sin_port = htons(kPort), .sin_addr.s_addr = INADDR_ANY };
    if (bind(fd, (struct sockaddr *)&a, sizeof a) || (kind == SOCK_STREAM && listen(fd, 4))) {
        NSLog(@"Could not listen: %s", strerror(errno));
        close(fd);
        return -1;
    }
    return fd;
}

static dispatch_source_t Watch(int fd, dispatch_block_t handler) {
    dispatch_source_t s = dispatch_source_create(DISPATCH_SOURCE_TYPE_READ, (uintptr_t)fd, 0,
                                                 dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0));
    dispatch_source_set_event_handler(s, handler);
    dispatch_source_set_cancel_handler(s, ^{ close(fd); });
    dispatch_resume(s);
    return s;
}

- (void)start {
    [self stop];
    NSData *device = DeviceId();
    int tcp = Bind(SOCK_STREAM), udp = Bind(SOCK_DGRAM);
    __weak LinkServer *weak = self;
    if (tcp >= 0) _accept = Watch(tcp, ^{
        struct sockaddr_in from;
        socklen_t n = sizeof from;
        int fd = accept(tcp, (struct sockaddr *)&from, &n);
        LinkServer *me = weak;
        if (fd < 0) return;
        if (!me) { close(fd); return; }
        // Apple's USB tunnel terminates on the device itself, so it is the only loopback peer.
        BOOL usb = ntohl(from.sin_addr.s_addr) == INADDR_LOOPBACK;
        (void)[[Link alloc] initWithSocket:fd usb:usb delegate:me->_delegate width:me->_w height:me->_h];
    });
    if (udp >= 0) _query = Watch(udp, ^{
        struct sockaddr_in from;
        socklen_t n = sizeof from;
        char q[16];
        ssize_t got = recvfrom(udp, q, sizeof q, 0, (struct sockaddr *)&from, &n);
        if (got != 5 || memcmp(q, "IPDD?", 5)) return;
        NSMutableData *answer = [NSMutableData dataWithBytes:"IPDD!" length:5];
        [answer appendData:device];
        sendto(udp, answer.bytes, answer.length, 0, (struct sockaddr *)&from, n);
    });
}

- (void)stop {
    if (_accept) dispatch_source_cancel(_accept);
    if (_query) dispatch_source_cancel(_query);
    _accept = _query = nil;
}

+ (NSString *)wifiAddress {
    struct ifaddrs *list = NULL;
    NSString *found = nil;
    if (getifaddrs(&list)) return nil;
    for (struct ifaddrs *i = list; i; i = i->ifa_next)
        if (i->ifa_addr && i->ifa_addr->sa_family == AF_INET && !strcmp(i->ifa_name, "en0"))
            found = @(inet_ntoa(((struct sockaddr_in *)i->ifa_addr)->sin_addr));
    freeifaddrs(list);
    return found;
}
@end
