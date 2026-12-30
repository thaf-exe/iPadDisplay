// The wire protocol, iPad side. The iPad listens; the PC always connects, because that is the
// only direction Apple's USB tunnel supports. See PROTOCOL.md.
#import <Foundation/Foundation.h>

typedef NS_ENUM(uint8_t, Msg) {
    MsgHello = 0x01, MsgPair = 0x02, MsgAuth = 0x03, MsgAuthOk = 0x04,
    MsgCodec = 0x10, MsgVideo = 0x11, MsgCursorPos = 0x12, MsgCursorShape = 0x13, MsgPing = 0x14, MsgConfig = 0x15, MsgCamera = 0x16, MsgCameraKeyframe = 0x17,
    MsgAck = 0x80, MsgTouch = 0x81, MsgKeyframeRequest = 0x82, MsgPong = 0x83,
    MsgCameraFormat = 0x84, MsgCameraFrame = 0x85, MsgCameraStatus = 0x86,
};

@class Link;

@protocol LinkDelegate <NSObject>
// All called on the link's own thread.
- (void)linkReady:(Link *)link;
/// `buffer` came from malloc and now belongs to the receiver; the payload is at `offset`.
- (void)link:(Link *)link message:(Msg)type buffer:(uint8_t *)buffer offset:(size_t)offset length:(size_t)length;
- (void)linkClosed:(Link *)link;
@end

/// One connection from a PC.
@interface Link : NSObject
@property (readonly) BOOL usb;
- (void)send:(Msg)type bytes:(const void *)bytes length:(size_t)length;
/// Camera frames still waiting to go out. A growing number means the cable or network is busy.
@property (readonly) int cameraBacklog;
- (void)sendCameraFrame:(NSData *)frame;
- (void)close;
@end

/// Accepts connections and answers discovery queries while the app is in front.
@interface LinkServer : NSObject
- (instancetype)initWithDelegate:(id<LinkDelegate>)delegate panelWidth:(int)w height:(int)h;
- (void)start;
- (void)stop;
+ (NSString *)wifiAddress;
@end
