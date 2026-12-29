#import <AVFoundation/AVFoundation.h>

/// H.264 on the A7's hardware decoder, straight to a system video layer. No GPU work of ours.
@interface Decoder : NSObject
/// Called for every frame once decoded (or given up on), with the time that took.
@property (copy) void (^finished)(uint32_t frame, uint32_t micros);
/// Called when only a key frame can restore the picture.
@property (copy) void (^needsKeyframe)(void);
/// 0 real-time, 1 not real-time, 2 system default, 3 real-time with playback hint, 4 synchronous.
/// Takes effect with the next parameter sets.
@property (atomic) uint8_t mode;
- (instancetype)initWithLayer:(AVSampleBufferDisplayLayer *)layer;
- (BOOL)setSps:(const uint8_t *)sps length:(size_t)spsLength pps:(const uint8_t *)pps length:(size_t)ppsLength;
/// Takes ownership of `buffer`, which came from malloc.
- (void)decode:(uint32_t)frame key:(BOOL)key buffer:(uint8_t *)buffer offset:(size_t)offset length:(size_t)length;
- (void)reset;
@end
