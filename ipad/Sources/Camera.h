#import <AVFoundation/AVFoundation.h>
#import "Link.h"

/// One of the iPad's cameras, compressed by the hardware H.264 encoder and sent to the PC.
/// Off unless the PC asks for it.
@interface Camera : NSObject
/// Main thread: whether the camera is on.
@property (copy) void (^changed)(BOOL on);
/// `request` is the payload of a Camera message.
- (void)handle:(const uint8_t *)request length:(size_t)length link:(Link *)link;
- (void)requestKeyframe;
- (void)stop;
@end
