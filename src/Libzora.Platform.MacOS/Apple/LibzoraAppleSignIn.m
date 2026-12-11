#import <AppKit/AppKit.h>
#import <AuthenticationServices/AuthenticationServices.h>
#import <Security/SecTask.h>

#define EXPORT __attribute__((visibility("default")))
typedef void (*LibzoraAppleCallback)(int64_t, int, const char *, const char *, const char *, const char *);
// Status values match MacOSAppleAuthorizationStatus. No token or Apple error is logged.
EXPORT int libzora_apple_signin_supported(void) {
    if (@available(macOS 10.15, *)) {
        if (![NSBundle.mainBundle.bundleIdentifier isEqualToString:@"io.github.kingstacker.libzora"]) return 0;
        SecTaskRef task = SecTaskCreateFromSelf(kCFAllocatorDefault);
        if (!task) return 0;
        CFTypeRef entitlement = SecTaskCopyValueForEntitlement(task, CFSTR("com.apple.developer.applesignin"), NULL);
        CFRelease(task);
        BOOL supported = entitlement && CFGetTypeID(entitlement) == CFArrayGetTypeID()
            && [(__bridge NSArray *)entitlement containsObject:@"Default"];
        if (entitlement) CFRelease(entitlement);
        return supported ? 1 : 0;
    }
    return 0;
}

API_AVAILABLE(macos(10.15))
@interface LibzoraAppleRequest : NSObject <ASAuthorizationControllerDelegate, ASAuthorizationControllerPresentationContextProviding>
@property(nonatomic) int64_t requestID;
@property(nonatomic) LibzoraAppleCallback callback;
@property(nonatomic, strong) NSWindow *window;
@property(nonatomic, strong) ASAuthorizationController *controller;
- (void)finish:(int)status token:(NSString *)token code:(NSString *)code email:(NSString *)email name:(NSString *)name;
@end

static NSMutableDictionary<NSNumber *, LibzoraAppleRequest *> *requests;
@implementation LibzoraAppleRequest
- (ASPresentationAnchor)presentationAnchorForAuthorizationController:(ASAuthorizationController *)controller {
    (void)controller;
    return self.window;
}
- (void)authorizationController:(ASAuthorizationController *)controller didCompleteWithAuthorization:(ASAuthorization *)authorization {
    (void)controller;
    if (![authorization.credential isKindOfClass:ASAuthorizationAppleIDCredential.class]) {
        [self finish:2 token:nil code:nil email:nil name:nil];
        return;
    }
    ASAuthorizationAppleIDCredential *credential = (ASAuthorizationAppleIDCredential *)authorization.credential;
    NSString *token = credential.identityToken ? [[NSString alloc] initWithData:credential.identityToken encoding:NSUTF8StringEncoding] : nil;
    NSString *code = credential.authorizationCode ? [[NSString alloc] initWithData:credential.authorizationCode encoding:NSUTF8StringEncoding] : nil;
    NSString *name = credential.fullName ? [NSPersonNameComponentsFormatter localizedStringFromPersonNameComponents:credential.fullName
        style:NSPersonNameComponentsFormatterStyleDefault options:0] : nil;
    name = [name stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet];
    [self finish:0 token:token code:code email:credential.email name:name.length ? name : nil];
}
- (void)authorizationController:(ASAuthorizationController *)controller didCompleteWithError:(NSError *)error {
    (void)controller;
    BOOL canceled = [error.domain isEqualToString:ASAuthorizationErrorDomain] && error.code == ASAuthorizationErrorCanceled;
    [self finish:canceled ? 1 : 2 token:nil code:nil email:nil name:nil];
}
- (void)finish:(int)status token:(NSString *)token code:(NSString *)code email:(NSString *)email name:(NSString *)name {
    // Retain self during dictionary removal. Late/duplicate delegate callbacks do nothing.
    LibzoraAppleRequest *keepAlive = self;
    LibzoraAppleCallback callback = self.callback;
    if (!callback) return;
    self.callback = NULL;
    self.controller.delegate = nil;
    self.controller.presentationContextProvider = nil;
    self.controller = nil;
    self.window = nil;
    [requests removeObjectForKey:@(self.requestID)];
    callback(keepAlive.requestID, status, token.UTF8String, code.UTF8String, email.UTF8String, name.UTF8String);
}
@end

EXPORT void libzora_apple_signin_start(int64_t requestID, const char *nonce, LibzoraAppleCallback callback) {
    // Copy managed input before returning; all AppKit interaction runs on the main queue.
    NSString *hash = nonce ? [NSString stringWithUTF8String:nonce] : nil;
    dispatch_async(dispatch_get_main_queue(), ^{
        if (@available(macOS 10.15, *)) {
            if (!libzora_apple_signin_supported() || hash.length != 64) {
                callback(requestID, 3, NULL, NULL, NULL, NULL);
                return;
            }
            NSWindow *window = NSApp.keyWindow ?: NSApp.mainWindow;
            if (!window) {
                callback(requestID, 2, NULL, NULL, NULL, NULL);
                return;
            }
            if (!requests) requests = [NSMutableDictionary new];
            LibzoraAppleRequest *delegate = [LibzoraAppleRequest new];
            delegate.requestID = requestID;
            delegate.callback = callback;
            delegate.window = window;
            ASAuthorizationAppleIDRequest *request = [[ASAuthorizationAppleIDProvider new] createRequest];
            request.requestedScopes = @[ASAuthorizationScopeFullName, ASAuthorizationScopeEmail];
            request.nonce = hash;
            ASAuthorizationController *controller = [[ASAuthorizationController alloc] initWithAuthorizationRequests:@[request]];
            delegate.controller = controller;
            controller.delegate = delegate;
            controller.presentationContextProvider = delegate;
            requests[@(requestID)] = delegate;
            [controller performRequests];
        } else {
            callback(requestID, 3, NULL, NULL, NULL, NULL);
        }
    });
}

EXPORT void libzora_apple_signin_cancel(int64_t requestID) {
    dispatch_async(dispatch_get_main_queue(), ^{
        if (@available(macOS 10.15, *)) {
            LibzoraAppleRequest *request = requests[@(requestID)];
            if (!request) return;
            // Older macOS has no cancel API: detach the delegate and drop the result safely.
            if (@available(macOS 13.0, *)) [request.controller cancel];
            [request finish:1 token:nil code:nil email:nil name:nil];
        }
    });
}
