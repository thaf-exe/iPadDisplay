#import "Camera.h"
#import <UIKit/UIKit.h>
#import <VideoToolbox/VideoToolbox.h>

typedef struct __attribute__((packed)) {
    uint8_t which; // 0 off, 1 front, 2 back
    uint16_t width, height;
    uint8_t fps;
    uint32_t bitsPerSecond;
} Request;

enum { StatusOff, StatusOn, StatusDenied, StatusFailed };

@interface Camera () <AVCaptureVideoDataOutputSampleBufferDelegate>
@end

@implementation Camera {
    dispatch_queue_t _queue;          // everything below belongs to it
    AVCaptureSession *_session;
    VTCompressionSessionRef _encoder;
    Request _request;
    Link *_link;
    BOOL _wantKey;
    AVCaptureVideoOrientation _orientation;
}

- (instancetype)init {
    if ((self = [super init])) {
        _queue = dispatch_queue_create("camera",
            dispatch_queue_attr_make_with_qos_class(DISPATCH_QUEUE_SERIAL, QOS_CLASS_USER_INITIATED, 0)); // below the display's work
        [NSNotificationCenter.defaultCenter addObserver:self selector:@selector(failed:)
                                                   name:AVCaptureSessionRuntimeErrorNotification object:nil];
        [NSNotificationCenter.defaultCenter addObserver:self selector:@selector(turned)
                                                   name:UIApplicationDidChangeStatusBarOrientationNotification object:nil];
    }
    return self;
}

- (void)handle:(const uint8_t *)request length:(size_t)length link:(Link *)link {
    if (length < sizeof(Request)) return;
    Request r;
    memcpy(&r, request, sizeof r);
    dispatch_async(_queue, ^{ [self apply:r link:link]; });
}

- (void)stop {
    dispatch_async(_queue, ^{ [self close]; });
}

- (void)requestKeyframe {
    dispatch_async(_queue, ^{ self->_wantKey = YES; });
}

- (void)apply:(Request)r link:(Link *)link {
    [self close];
    _link = link;
    _request = r;
    if (r.which == 0) { [self report:StatusOff]; return; }

    AVAuthorizationStatus allowed = [AVCaptureDevice authorizationStatusForMediaType:AVMediaTypeVideo];
    if (allowed == AVAuthorizationStatusNotDetermined) {
        [AVCaptureDevice requestAccessForMediaType:AVMediaTypeVideo completionHandler:^(BOOL granted) {
            dispatch_async(self->_queue, ^{
                // The PC may have changed its mind while the question was on screen.
                if (self->_link != link || self->_request.which != r.which) return;
                if (granted) [self open]; else [self report:StatusDenied];
            });
        }];
        return;
    }
    if (allowed != AVAuthorizationStatusAuthorized) { [self report:StatusDenied]; return; }
    [self open];
}

- (void)report:(uint8_t)status {
    uint8_t m[2] = { _request.which, status };
    [_link send:MsgCameraStatus bytes:m length:sizeof m];
    BOOL on = status == StatusOn;
    dispatch_async(dispatch_get_main_queue(), ^{ if (self.changed) self.changed(on); });
}

- (void)close {
    if (_session) {
        [_session stopRunning];
        _session = nil;
        dispatch_async(dispatch_get_main_queue(), ^{ if (self.changed) self.changed(NO); });
    }
    if (_encoder) {
        VTCompressionSessionInvalidate(_encoder);
        CFRelease(_encoder);
        _encoder = NULL;
    }
}

- (void)open {
    AVCaptureDevice *device = [AVCaptureDevice defaultDeviceWithDeviceType:AVCaptureDeviceTypeBuiltInWideAngleCamera
        mediaType:AVMediaTypeVideo position:_request.which == 1 ? AVCaptureDevicePositionFront : AVCaptureDevicePositionBack];
    AVCaptureDeviceInput *input = device ? [AVCaptureDeviceInput deviceInputWithDevice:device error:nil] : nil;
    AVCaptureSession *session = [AVCaptureSession new];
    AVCaptureVideoDataOutput *output = [AVCaptureVideoDataOutput new];
    if (!input || ![session canAddInput:input] || ![session canAddOutput:output]) { [self report:StatusFailed]; return; }

    [session beginConfiguration];
    [session addInput:input];
    [session addOutput:output];
    // The front camera stops at 720p.
    BOOL full = _request.height > 720 && [session canSetSessionPreset:AVCaptureSessionPreset1920x1080];
    session.sessionPreset = full ? AVCaptureSessionPreset1920x1080 : AVCaptureSessionPreset1280x720;
    output.videoSettings = @{ (id)kCVPixelBufferPixelFormatTypeKey : @(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange) }; // native: no conversion
    output.alwaysDiscardsLateVideoFrames = YES;
    [output setSampleBufferDelegate:self queue:_queue];
    [session commitConfiguration];

    if ([device lockForConfiguration:nil]) {
        CMTime frame = CMTimeMake(1, MAX(5, MIN(30, _request.fps)));
        device.activeVideoMinFrameDuration = frame;
        device.activeVideoMaxFrameDuration = frame;
        [device unlockForConfiguration];
    }
    _session = session;
    _orientation = 0;
    _wantKey = YES;
    [session startRunning];
    if (!session.running) { [self close]; [self report:StatusFailed]; return; }
    [self report:StatusOn];
    [self turned];
}

/// Keeps the picture upright whichever way the iPad stands.
- (void)turned {
    dispatch_async(dispatch_get_main_queue(), ^{
        AVCaptureVideoOrientation o = UIApplication.sharedApplication.statusBarOrientation == UIInterfaceOrientationLandscapeLeft
            ? AVCaptureVideoOrientationLandscapeLeft : AVCaptureVideoOrientationLandscapeRight;
        dispatch_async(self->_queue, ^{
            AVCaptureConnection *c = [self->_session.outputs.firstObject connectionWithMediaType:AVMediaTypeVideo];
            if (!c || self->_orientation == o) return;
            self->_orientation = o;
            if (c.supportsVideoOrientation) c.videoOrientation = o;
        });
    });
}

- (void)failed:(NSNotification *)n {
    dispatch_async(_queue, ^{
        if (n.object != self->_session || !self->_session) return;
        NSLog(@"Camera stopped: %@", n.userInfo[AVCaptureSessionErrorKey]);
        [self close];
        [self report:StatusFailed];
    });
}

- (BOOL)openEncoderWidth:(int32_t)w height:(int32_t)h {
    OSStatus r = VTCompressionSessionCreate(NULL, w, h, kCMVideoCodecType_H264, NULL, NULL, NULL, NULL, NULL, &_encoder);
    if (r != noErr) { NSLog(@"Camera encoder did not start: %d", (int)r); _encoder = NULL; return NO; }
    int fps = MAX(5, MIN(30, _request.fps));
    double bytesPerSecond = _request.bitsPerSecond / 8.0;
    NSDictionary *settings = @{
        (id)kVTCompressionPropertyKey_RealTime : @YES,
        (id)kVTCompressionPropertyKey_AllowFrameReordering : @NO,
        (id)kVTCompressionPropertyKey_ProfileLevel : (id)kVTProfileLevel_H264_High_AutoLevel,
        (id)kVTCompressionPropertyKey_AverageBitRate : @(_request.bitsPerSecond),
        // No burst longer than a quarter second at twice the rate, so the display keeps its share.
        (id)kVTCompressionPropertyKey_DataRateLimits : @[ @(bytesPerSecond / 2), @0.25 ],
        (id)kVTCompressionPropertyKey_ExpectedFrameRate : @(fps),
        (id)kVTCompressionPropertyKey_MaxKeyFrameInterval : @(fps * 600), // on request only
        (id)kVTCompressionPropertyKey_ColorPrimaries : (id)kCVImageBufferColorPrimaries_ITU_R_709_2,
        (id)kVTCompressionPropertyKey_TransferFunction : (id)kCVImageBufferTransferFunction_ITU_R_709_2,
        (id)kVTCompressionPropertyKey_YCbCrMatrix : (id)kCVImageBufferYCbCrMatrix_ITU_R_709_2,
    };
    for (NSString *key in settings) {
        r = VTSessionSetProperty(_encoder, (__bridge CFStringRef)key, (__bridge CFTypeRef)settings[key]);
        if (r != noErr) NSLog(@"Camera encoder ignored %@: %d", key, (int)r);
    }
    return YES;
}

- (void)captureOutput:(AVCaptureOutput *)output didOutputSampleBuffer:(CMSampleBufferRef)sample fromConnection:(AVCaptureConnection *)connection {
    CVImageBufferRef image = CMSampleBufferGetImageBuffer(sample);
    Link *link = _link;
    // Skipping a frame before it is encoded costs nothing; dropping one later would break the stream.
    if (!image || !_session || link.cameraBacklog >= 2) return;
    if (!_encoder && ![self openEncoderWidth:(int32_t)CVPixelBufferGetWidth(image) height:(int32_t)CVPixelBufferGetHeight(image)]) {
        [self close];
        [self report:StatusFailed];
        return;
    }
    CMTime at = CMSampleBufferGetPresentationTimeStamp(sample);
    NSDictionary *how = _wantKey ? @{ (id)kVTEncodeFrameOptionKey_ForceKeyFrame : @YES } : nil;
    _wantKey = NO;
    uint8_t which = _request.which;
    OSStatus r = VTCompressionSessionEncodeFrameWithOutputHandler(_encoder, image, at, kCMTimeInvalid, (__bridge CFDictionaryRef)how, NULL,
        ^(OSStatus status, VTEncodeInfoFlags flags, CMSampleBufferRef encoded) {
            if (status == noErr && encoded && !(flags & kVTEncodeInfo_FrameDropped)) [Camera send:encoded camera:which link:link];
        });
    if (r != noErr) {
        NSLog(@"Camera frame not encoded: %d", (int)r);
        VTCompressionSessionInvalidate(_encoder);
        CFRelease(_encoder);
        _encoder = NULL; // a fresh one starts with the next frame
        _wantKey = YES;
    }
}

+ (void)send:(CMSampleBufferRef)encoded camera:(uint8_t)which link:(Link *)link {
    CFArrayRef list = CMSampleBufferGetSampleAttachmentsArray(encoded, false);
    BOOL key = !list || !CFDictionaryContainsKey(CFArrayGetValueAtIndex(list, 0), kCMSampleAttachmentKey_NotSync);
    if (key) {
        CMFormatDescriptionRef format = CMSampleBufferGetFormatDescription(encoded);
        const uint8_t *sps, *pps;
        size_t spsLength, ppsLength;
        if (CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, 0, &sps, &spsLength, NULL, NULL) != noErr ||
            CMVideoFormatDescriptionGetH264ParameterSetAtIndex(format, 1, &pps, &ppsLength, NULL, NULL) != noErr) return;
        CMVideoDimensions size = CMVideoFormatDescriptionGetDimensions(format);
        uint16_t n[4] = { (uint16_t)size.width, (uint16_t)size.height, (uint16_t)spsLength, (uint16_t)ppsLength };
        NSMutableData *m = [NSMutableData dataWithBytes:&which length:1];
        [m appendBytes:n length:sizeof n];
        [m appendBytes:sps length:spsLength];
        [m appendBytes:pps length:ppsLength];
        [link send:MsgCameraFormat bytes:m.bytes length:m.length];
    }
    CMBlockBufferRef data = CMSampleBufferGetDataBuffer(encoded);
    size_t length = data ? CMBlockBufferGetDataLength(data) : 0;
    if (!length) return;
    // Payload: key, age of the picture in microseconds, then NAL units with 4-byte lengths as encoded.
    NSMutableData *m = [NSMutableData dataWithLength:5 + length];
    uint8_t *p = m.mutableBytes;
    p[0] = key;
    if (CMBlockBufferCopyDataBytes(data, 0, length, p + 5) != noErr) return;
    CMTime age = CMTimeSubtract(CMClockGetTime(CMClockGetHostTimeClock()), CMSampleBufferGetPresentationTimeStamp(encoded));
    uint32_t micros = (uint32_t)MAX(0, CMTimeGetSeconds(age) * 1e6);
    memcpy(p + 1, &micros, 4);
    [link sendCameraFrame:m];
}
@end
