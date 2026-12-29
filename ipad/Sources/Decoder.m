#import "Decoder.h"
#import <VideoToolbox/VideoToolbox.h>

@implementation Decoder {
    AVSampleBufferDisplayLayer *_layer;
    CMVideoFormatDescriptionRef _format;
    VTDecompressionSessionRef _session;
    BOOL _waitingForKey;
}

- (instancetype)initWithLayer:(AVSampleBufferDisplayLayer *)layer {
    if ((self = [super init])) { _layer = layer; _waitingForKey = YES; }
    return self;
}

- (void)dealloc { [self reset]; }

- (void)closeSession {
    if (!_session) return;
    VTDecompressionSessionWaitForAsynchronousFrames(_session);
    VTDecompressionSessionInvalidate(_session);
    CFRelease(_session);
    _session = NULL;
}

- (void)reset {
    @synchronized (self) {
        [self closeSession];
        if (_format) { CFRelease(_format); _format = NULL; }
        _waitingForKey = YES;
    }
}

- (BOOL)setSps:(const uint8_t *)sps length:(size_t)spsLength pps:(const uint8_t *)pps length:(size_t)ppsLength {
    @synchronized (self) {
        [self reset];
        const uint8_t *sets[] = { sps, pps };
        const size_t sizes[] = { spsLength, ppsLength };
        OSStatus r = CMVideoFormatDescriptionCreateFromH264ParameterSets(NULL, 2, sets, sizes, 4, &_format);
        if (r != noErr) { NSLog(@"Bad parameter sets: %d", (int)r); return NO; }
        return [self openSession];
    }
}

- (BOOL)openSession {
    NSDictionary *pixels = @{
        (id)kCVPixelBufferPixelFormatTypeKey : @(kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange), // the decoder's own format
        (id)kCVPixelBufferIOSurfacePropertiesKey : @{},
    };
    OSStatus r = VTDecompressionSessionCreate(NULL, _format, NULL, (__bridge CFDictionaryRef)pixels, NULL, &_session);
    if (r != noErr) { NSLog(@"Decoder did not start: %d", (int)r); _session = NULL; return NO; }
    uint8_t mode = self.mode;
    if (mode != 2) VTSessionSetProperty(_session, kVTDecompressionPropertyKey_RealTime, mode == 1 ? kCFBooleanFalse : kCFBooleanTrue);
    return YES;
}

- (void)decode:(uint32_t)frame key:(BOOL)key buffer:(uint8_t *)buffer offset:(size_t)offset length:(size_t)length {
    @synchronized (self) {
        CFAbsoluteTime start = CFAbsoluteTimeGetCurrent();
        CMBlockBufferRef block = NULL;
        CMSampleBufferRef sample = NULL;
        // The block frees `buffer` (kCFAllocatorMalloc), so the network data is never copied.
        OSStatus r = CMBlockBufferCreateWithMemoryBlock(NULL, buffer, offset + length, kCFAllocatorMalloc, NULL, offset, length, 0, &block);
        if (r != noErr) free(buffer);
        if (r == noErr && (!_format || (_waitingForKey && !key))) r = kVTInvalidSessionErr;
        if (r == noErr && !_session && ![self openSession]) r = kVTInvalidSessionErr;
        if (r == noErr) r = CMSampleBufferCreateReady(NULL, block, _format, 1, 0, NULL, 1, &length, &sample);
        if (r == noErr) {
            __weak Decoder *weak = self;
            VTDecodeFrameFlags how = self.mode == 4 ? 0 : kVTDecodeFrame_EnableAsynchronousDecompression;
            if (self.mode == 3) how |= kVTDecodeFrame_1xRealTimePlayback;
            // No temporal reordering is requested, so frames come out as soon as they are done.
            r = VTDecompressionSessionDecodeFrameWithOutputHandler(_session, sample, how, NULL,
                ^(OSStatus status, VTDecodeInfoFlags flags, CVImageBufferRef image, CMTime pts, CMTime duration) {
                    Decoder *me = weak;
                    if (status == noErr && image) [me show:image];
                    else if (status != noErr && me.needsKeyframe) me.needsKeyframe();
                    if (me.finished) me.finished(frame, (uint32_t)((CFAbsoluteTimeGetCurrent() - start) * 1e6));
                });
        }
        if (sample) CFRelease(sample);
        if (block) CFRelease(block);
        if (r == noErr) { _waitingForKey = NO; return; }

        // iOS revokes the decoder when the app leaves the screen; start again from a key frame.
        NSLog(@"Decode failed: %d", (int)r);
        [self closeSession];
        if (!_waitingForKey || key) { _waitingForKey = YES; if (self.needsKeyframe) self.needsKeyframe(); }
        if (self.finished) self.finished(frame, 0); // the PC must not wait for this one
    }
}

- (void)show:(CVImageBufferRef)image {
    CMVideoFormatDescriptionRef format = NULL;
    CMSampleBufferRef sample = NULL;
    CMSampleTimingInfo timing = { kCMTimeInvalid, kCMTimeInvalid, kCMTimeInvalid };
    if (CMVideoFormatDescriptionCreateForImageBuffer(NULL, image, &format) == noErr &&
        CMSampleBufferCreateReadyWithImageBuffer(NULL, image, format, &timing, &sample) == noErr) {
        CFMutableDictionaryRef a = (CFMutableDictionaryRef)CFArrayGetValueAtIndex(CMSampleBufferGetSampleAttachmentsArray(sample, true), 0);
        CFDictionarySetValue(a, kCMSampleAttachmentKey_DisplayImmediately, kCFBooleanTrue);
        if (_layer.status == AVQueuedSampleBufferRenderingStatusFailed) [_layer flush];
        [_layer enqueueSampleBuffer:sample];
    }
    if (sample) CFRelease(sample);
    if (format) CFRelease(format);
}
@end
