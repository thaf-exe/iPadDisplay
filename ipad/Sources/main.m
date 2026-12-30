#import <UIKit/UIKit.h>
#import "Camera.h"
#import "Decoder.h"
#import "Link.h"

static const int kMaxTouches = 10;

@interface ScreenController : UIViewController <LinkDelegate>
- (void)resume;
- (void)pause;
@end

@implementation ScreenController {
    LinkServer *_server;
    AVSampleBufferDisplayLayer *_video;
    CALayer *_cursor;
    UILabel *_label;
    Decoder *_decoder;
    Camera *_camera;
    UILabel *_badge;            // shown whenever the camera is on
    CGSize _desktop;            // pixels; main thread
    CGPoint _cursorAt;          // desktop pixels; main thread
    Link *_link;                // guarded by @synchronized(self)
    UITouch *__unsafe_unretained _touches[kMaxTouches]; // identity only, never dereferenced
}

- (BOOL)prefersStatusBarHidden { return YES; }
- (UIRectEdge)preferredScreenEdgesDeferringSystemGestures { return UIRectEdgeAll; }
- (UIInterfaceOrientationMask)supportedInterfaceOrientations { return UIInterfaceOrientationMaskLandscape; }

- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor = UIColor.blackColor;
    self.view.multipleTouchEnabled = YES;

    _video = [AVSampleBufferDisplayLayer new];
    _video.videoGravity = AVLayerVideoGravityResizeAspect;
    [self.view.layer addSublayer:_video];

    _cursor = [CALayer new];
    _cursor.anchorPoint = CGPointZero;
    _cursor.hidden = YES;
    [self.view.layer addSublayer:_cursor];

    _label = [[UILabel alloc] initWithFrame:self.view.bounds];
    _label.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    _label.textAlignment = NSTextAlignmentCenter;
    _label.numberOfLines = 0;
    _label.textColor = [UIColor colorWithWhite:0.75 alpha:1];
    _label.font = [UIFont systemFontOfSize:22];
    [self.view addSubview:_label];

    __weak ScreenController *weak = self;
    _decoder = [[Decoder alloc] initWithLayer:_video];
    _decoder.finished = ^(uint32_t frame, uint32_t micros) {
        uint32_t ack[2] = { frame, micros };
        [[weak current] send:MsgAck bytes:ack length:sizeof ack];
    };
    _decoder.needsKeyframe = ^{ [[weak current] send:MsgKeyframeRequest bytes:NULL length:0]; };

    _badge = [[UILabel alloc] initWithFrame:CGRectMake(0, 8, 130, 26)];
    _badge.text = @"\u25CF Camera on";
    _badge.textAlignment = NSTextAlignmentCenter;
    _badge.font = [UIFont boldSystemFontOfSize:14];
    _badge.textColor = UIColor.whiteColor;
    _badge.backgroundColor = [UIColor colorWithRed:0.75 green:0.1 blue:0.1 alpha:1];
    _badge.layer.cornerRadius = 13;
    _badge.clipsToBounds = YES;
    _badge.hidden = YES;
    [self.view addSubview:_badge];
    _camera = [Camera new];
    _camera.changed = ^(BOOL on) {
        ScreenController *me = weak;
        if (me) me->_badge.hidden = !on;
    };

    CGSize px = UIScreen.mainScreen.nativeBounds.size; // always reported in portrait
    _server = [[LinkServer alloc] initWithDelegate:self panelWidth:(int)MAX(px.width, px.height) height:(int)MIN(px.width, px.height)];
    [self showWaiting];
}

- (Link *)current { @synchronized (self) { return _link; } }

- (void)resume { [_server start]; [self showWaiting]; }

- (void)pause {
    [_camera stop];
    [_server stop];
    [[self current] close];
}

- (void)showWaiting {
    if ([self current]) return;
    NSString *ip = [LinkServer wifiAddress];
    _label.text = [NSString stringWithFormat:@"Waiting for your PC\n\nConnect the USB cable, or use the same Wi-Fi%@",
                   ip ? [NSString stringWithFormat:@"\n%@", ip] : @""];
    _label.hidden = NO;
    _cursor.hidden = YES;
    [_video flushAndRemoveImage];
    UIApplication.sharedApplication.idleTimerDisabled = NO;
}

// ---- layout -------------------------------------------------------------------------------

/// Where the desktop appears on screen, in points.
- (CGRect)desktopRect {
    CGRect b = self.view.bounds;
    return _desktop.width > 0 ? AVMakeRectWithAspectRatioInsideRect(_desktop, b) : b;
}

- (void)viewDidLayoutSubviews {
    [super viewDidLayoutSubviews];
    [CATransaction begin];
    CATransaction.disableActions = YES;
    _video.frame = self.view.bounds;
    _badge.center = CGPointMake(CGRectGetMidX(self.view.bounds), _badge.center.y);
    [self placeCursor];
    [CATransaction commit];
}

- (void)placeCursor {
    if (_desktop.width <= 0) return;
    CGRect r = [self desktopRect];
    CGFloat scale = r.size.width / _desktop.width;
    CGImageRef image = (__bridge CGImageRef)_cursor.contents;
    if (image) _cursor.bounds = CGRectMake(0, 0, CGImageGetWidth(image) * scale, CGImageGetHeight(image) * scale);
    _cursor.position = CGPointMake(r.origin.x + _cursorAt.x * scale, r.origin.y + _cursorAt.y * scale);
}

// ---- messages from the PC (link thread) ---------------------------------------------------

- (void)linkReady:(Link *)link {
    Link *old;
    @synchronized (self) { old = _link; _link = link; }
    [old close]; // a cable replaces Wi-Fi
    [_camera stop];
    [_decoder reset];
    dispatch_async(dispatch_get_main_queue(), ^{
        self->_label.hidden = YES;
        UIApplication.sharedApplication.idleTimerDisabled = YES;
    });
}

- (void)linkClosed:(Link *)link {
    @synchronized (self) {
        if (_link != link) return;
        _link = nil;
    }
    [_camera stop];
    dispatch_async(dispatch_get_main_queue(), ^{ [self showWaiting]; });
}

- (void)link:(Link *)link message:(Msg)type buffer:(uint8_t *)buffer offset:(size_t)offset length:(size_t)n {
    const uint8_t *p = buffer + offset;
    if (link != [self current]) { free(buffer); return; }

    if (type == MsgVideo && n > 5) {
        uint32_t frame;
        memcpy(&frame, p, 4);
        [_decoder decode:frame key:p[4] & 1 buffer:buffer offset:offset + 5 length:n - 5];
        return; // the decoder owns the buffer now
    }
    if (type == MsgConfig && n >= 1) {
        _decoder.mode = p[0];
    } else if (type == MsgCamera) {
        [_camera handle:p length:n link:link];
    } else if (type == MsgCameraKeyframe) {
        [_camera requestKeyframe];
    } else if (type == MsgCodec && n >= 8) {
        uint16_t v[4];
        memcpy(v, p, 8);
        if (n >= (size_t)8 + v[2] + v[3]) {
            [_decoder setSps:p + 8 length:v[2] pps:p + 8 + v[2] length:v[3]];
            CGSize size = CGSizeMake(v[0], v[1]);
            dispatch_async(dispatch_get_main_queue(), ^{
                self->_desktop = size;
                [CATransaction begin];
                CATransaction.disableActions = YES;
                [self placeCursor];
                [CATransaction commit];
            });
        }
    } else if (type == MsgCursorPos && n >= 5) {
        int16_t at[2];
        memcpy(at, p, 4);
        BOOL visible = p[4] != 0;
        CGPoint where = CGPointMake(at[0], at[1]);
        dispatch_async(dispatch_get_main_queue(), ^{
            [CATransaction begin];
            CATransaction.disableActions = YES;
            self->_cursorAt = where;
            self->_cursor.hidden = !visible || ![self current];
            [self placeCursor];
            [CATransaction commit];
        });
    } else if (type == MsgCursorShape && n >= 4) {
        uint16_t s[2];
        memcpy(s, p, 4);
        if (s[0] && s[1] && n == 4 + (size_t)s[0] * s[1] * 4) {
            CGDataProviderRef data = CGDataProviderCreateWithCFData((__bridge CFDataRef)[NSData dataWithBytes:p + 4 length:n - 4]);
            CGColorSpaceRef rgb = CGColorSpaceCreateDeviceRGB();
            CGImageRef image = CGImageCreate(s[0], s[1], 8, 32, s[0] * 4u, rgb,
                (CGBitmapInfo)kCGBitmapByteOrder32Little | (CGBitmapInfo)kCGImageAlphaPremultipliedFirst, data, NULL, true, kCGRenderingIntentDefault);
            id contents = CFBridgingRelease(image);
            CGColorSpaceRelease(rgb);
            CGDataProviderRelease(data);
            dispatch_async(dispatch_get_main_queue(), ^{
                [CATransaction begin];
                CATransaction.disableActions = YES;
                self->_cursor.contents = contents;
                [self placeCursor];
                [CATransaction commit];
            });
        }
    }
    free(buffer);
}

// ---- touch --------------------------------------------------------------------------------

- (void)forward:(NSSet<UITouch *> *)touches phase:(uint8_t)phase {
    CGRect r = [self desktopRect];
    uint8_t msg[1 + kMaxTouches * 6];
    int n = 0;
    for (UITouch *t in touches) {
        CGPoint at = [t preciseLocationInView:self.view];
        int slot = -1;
        for (int i = 0; i < kMaxTouches && slot < 0; i++) if (_touches[i] == t) slot = i;
        if (slot < 0) {
            // Ignore fingers that start on the black bars.
            if (phase != 0 || _desktop.width <= 0 || !CGRectContainsPoint(r, at)) continue;
            for (int i = 0; i < kMaxTouches && slot < 0; i++) if (!_touches[i]) slot = i;
            if (slot < 0) continue;
            _touches[slot] = t;
        }
        if (phase == 2) _touches[slot] = nil;
        uint16_t x = (uint16_t)(MIN(MAX((at.x - r.origin.x) / r.size.width, 0), 1) * 65535);
        uint16_t y = (uint16_t)(MIN(MAX((at.y - r.origin.y) / r.size.height, 0), 1) * 65535);
        uint8_t *e = msg + 1 + n * 6;
        e[0] = (uint8_t)slot;
        e[1] = phase;
        memcpy(e + 2, &x, 2);
        memcpy(e + 4, &y, 2);
        if (++n == kMaxTouches) break;
    }
    if (!n) return;
    msg[0] = (uint8_t)n;
    [[self current] send:MsgTouch bytes:msg length:1 + (size_t)n * 6];
}

- (void)touchesBegan:(NSSet<UITouch *> *)t withEvent:(UIEvent *)e { [self forward:t phase:0]; }
- (void)touchesMoved:(NSSet<UITouch *> *)t withEvent:(UIEvent *)e { [self forward:t phase:1]; }
- (void)touchesEnded:(NSSet<UITouch *> *)t withEvent:(UIEvent *)e { [self forward:t phase:2]; }
- (void)touchesCancelled:(NSSet<UITouch *> *)t withEvent:(UIEvent *)e { [self forward:t phase:2]; }
@end

@interface AppDelegate : UIResponder <UIApplicationDelegate>
@property (strong, nonatomic) UIWindow *window;
@end

@implementation AppDelegate {
    ScreenController *_screen;
}
- (BOOL)application:(UIApplication *)app didFinishLaunchingWithOptions:(NSDictionary *)options {
    _screen = [ScreenController new];
    self.window = [[UIWindow alloc] initWithFrame:UIScreen.mainScreen.bounds];
    self.window.rootViewController = _screen;
    [self.window makeKeyAndVisible];
    [_screen resume];
    return YES;
}
// iOS reclaims sockets and the video decoder from suspended apps, so give both up cleanly.
- (void)applicationDidEnterBackground:(UIApplication *)app { [_screen pause]; }
- (void)applicationWillEnterForeground:(UIApplication *)app { [_screen resume]; }
@end

int main(int argc, char *argv[]) {
    @autoreleasepool { return UIApplicationMain(argc, argv, nil, NSStringFromClass([AppDelegate class])); }
}
