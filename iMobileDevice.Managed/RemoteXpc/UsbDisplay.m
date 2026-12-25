// Capture only the iOS screen device selected by the paired USB session.
// Never fall back to a default camera or attach an audio output.
#import <AVFoundation/AVFoundation.h>
#import <CoreMediaIO/CMIOHardware.h>
#import <CoreImage/CoreImage.h>
#import <ImageIO/ImageIO.h>
#include <stdio.h>
#include <signal.h>
#include <poll.h>
#include <arpa/inet.h>

static BOOL parentClosed(void) {
    struct pollfd input = { .fd = fileno(stdin), .events = POLLIN };
    return poll(&input, 1, 0) > 0;
}

@interface UsbFrames : NSObject<AVCaptureVideoDataOutputSampleBufferDelegate>
@property(nonatomic, strong) CIContext *context;
@property(atomic) NSUInteger sent;
@property(atomic) BOOL closed;
@property(nonatomic) double last;
@end

@implementation UsbFrames
- (void)captureOutput:(AVCaptureOutput *)output didOutputSampleBuffer:(CMSampleBufferRef)sample
       fromConnection:(AVCaptureConnection *)connection {
    @autoreleasepool {
        CVImageBufferRef buffer = CMSampleBufferGetImageBuffer(sample);
        if (!buffer || self.closed) return;
        double timestamp = CMTimeGetSeconds(CMSampleBufferGetPresentationTimeStamp(sample));
        // Bound encoding cost even if the device delivers 60 Hz or faster.
        if (timestamp > self.last && timestamp - self.last < 0.031) return;
        self.last = timestamp;
        CIImage *image = [CIImage imageWithCVPixelBuffer:buffer];
        CGColorSpaceRef space = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
        NSData *jpeg = [self.context JPEGRepresentationOfImage:image colorSpace:space
            options:@{(__bridge NSString *)kCGImageDestinationLossyCompressionQuality:@0.76}];
        CGColorSpaceRelease(space);
        if (!jpeg.length) return;
        if (fprintf(stdout, "--frame\r\nContent-Type: image/jpeg\r\nContent-Length: %lu\r\n\r\n",
                    (unsigned long)jpeg.length) < 0 ||
            fwrite(jpeg.bytes, 1, jpeg.length, stdout) != jpeg.length ||
            fputs("\r\n", stdout) < 0 || fflush(stdout) != 0) {
            self.closed = YES;
            return;
        }
        self.sent++;
    }
}
@end

int main(void) {
    @autoreleasepool {
        signal(SIGPIPE, SIG_IGN);
        uint32_t length;
        if (fread(&length, sizeof(length), 1, stdin) != 1) return 1;
        length = ntohl(length);
        if (!length || length > 4096) return 1;
        NSMutableData *data = [NSMutableData dataWithLength:length];
        if (fread(data.mutableBytes, 1, length, stdin) != length) return 1;
        NSString *name = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
        if (!name.length) return 1;
        CMIOObjectPropertyAddress prop = {kCMIOHardwarePropertyAllowScreenCaptureDevices,
            kCMIOObjectPropertyScopeGlobal, kCMIOObjectPropertyElementMain};
        UInt32 allow = 1;
        if (CMIOObjectSetPropertyData(kCMIOObjectSystemObject, &prop, 0, NULL, sizeof(allow), &allow)) return 2;

        AVCaptureDevice *selected = nil;
        for (int attempt = 0; attempt < 8 && !selected && !parentClosed(); attempt++) {
            [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:0.3]];
            int screens = 0;
            for (AVCaptureDevice *device in [AVCaptureDevice devicesWithMediaType:AVMediaTypeMuxed]) {
                if (CMFormatDescriptionGetMediaSubType(device.activeFormat.formatDescription) != 'isr ') continue;
                if (++screens > 1) return 3;
                if (device.connected && ![device.localizedName isEqualToString:name]) return 3;
                if (device.connected) selected = device;
            }
        }
        if (parentClosed()) return 0;
        if (!selected) return 7; // No screen enumerated. A fresh process can retry discovery.
        AVCaptureSession *session = [AVCaptureSession new];
        AVCaptureDeviceInput *input = [AVCaptureDeviceInput deviceInputWithDevice:selected error:NULL];
        if (!input || ![session canAddInput:input]) return 4;
        [session addInput:input];
        if ([session canSetSessionPreset:AVCaptureSessionPresetHigh]) session.sessionPreset = AVCaptureSessionPresetHigh;
        AVCaptureVideoDataOutput *video = [AVCaptureVideoDataOutput new];
        video.alwaysDiscardsLateVideoFrames = YES;
        video.videoSettings = @{(NSString *)kCVPixelBufferPixelFormatTypeKey:@(kCVPixelFormatType_32BGRA)};
        UsbFrames *frames = [UsbFrames new];
        frames.context = [CIContext contextWithOptions:@{kCIContextCacheIntermediates:@NO}];
        dispatch_queue_t queue = dispatch_queue_create("imobile.usb.frames", DISPATCH_QUEUE_SERIAL);
        [video setSampleBufferDelegate:frames queue:queue];
        if (![session canAddOutput:video]) return 5;
        [session addOutput:video];
        [session startRunning];
        NSUInteger previous = 0;
        int idle = 0;
        while (session.running && selected.connected && !frames.closed && !parentClosed() && idle < 60) {
            @autoreleasepool {
                [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:0.25]];
                NSUInteger count = frames.sent;
                idle = count == previous ? idle + 1 : 0;
                previous = count;
            }
        }
        [session stopRunning];
        [video setSampleBufferDelegate:nil queue:NULL];
        [session removeOutput:video];
        [session removeInput:input];
        allow = 0;
        CMIOObjectSetPropertyData(kCMIOObjectSystemObject, &prop, 0, NULL, sizeof(allow), &allow);
        return frames.sent ? 0 : 6;
    }
}
