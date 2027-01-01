#import <AppKit/AppKit.h>
#import <MediaPlayer/MediaPlayer.h>

// Updates and teardown run on the AppKit thread. A remote command block can
// outlive removal, so it captures only the process-lifetime callback and ID.
typedef int (*CommandHandler)(int64_t session, int command);
static int64_t currentSession;
static NSArray<MPRemoteCommand *> *commands;
static NSMutableArray *targets;
static NSString *coverPath;
static MPMediaItemArtwork *artwork;

__attribute__((visibility("default")))
void lz_media_clear(int64_t session) {
    @autoreleasepool {
        if (!currentSession || currentSession != session) return;
        currentSession = 0;
        for (NSUInteger i = 0; i < targets.count; i++) {
            commands[i].enabled = NO;
            [commands[i] removeTarget:targets[i]];
        }
        targets = nil;
        commands = nil;
        MPNowPlayingInfoCenter *center = MPNowPlayingInfoCenter.defaultCenter;
        center.playbackState = MPNowPlayingPlaybackStateStopped;
        center.nowPlayingInfo = nil;
        coverPath = nil;
        artwork = nil;
    }
}

static void registerCommands(int64_t session, CommandHandler handler) {
    lz_media_clear(currentSession);
    currentSession = session;
    MPRemoteCommandCenter *center = MPRemoteCommandCenter.sharedCommandCenter;
    // Bit order matches TtsMediaCommand in Core.
    commands = @[center.playCommand, center.pauseCommand, center.togglePlayPauseCommand,
                 center.previousTrackCommand, center.nextTrackCommand];
    targets = [NSMutableArray array];
    for (NSUInteger i = 0; i < commands.count; i++) {
        int kind = 1 << i;
        id target = [commands[i] addTargetWithHandler:^MPRemoteCommandHandlerStatus(MPRemoteCommandEvent *event) {
            (void)event;
            return handler(session, kind) ? MPRemoteCommandHandlerStatusSuccess : MPRemoteCommandHandlerStatusCommandFailed;
        }];
        [targets addObject:target];
    }
}

__attribute__((visibility("default")))
void lz_media_update(int64_t session, CommandHandler handler, int enabled, const char *title,
                     const char *author, const char *album, const char *path, double speed, int paused) {
    @autoreleasepool {
        if (session != currentSession) registerCommands(session, handler);
        for (NSUInteger i = 0; i < commands.count; i++) commands[i].enabled = (enabled & (1 << i)) != 0;
        NSString *file = path ? @(path) : @"";
        if (![coverPath isEqualToString:file]) {
            coverPath = file;
            artwork = nil;
            NSImage *image = file.length ? [[NSImage alloc] initWithContentsOfFile:file] : nil;
            if (image.isValid && image.size.width > 0 && image.size.height > 0) {
                artwork = [[MPMediaItemArtwork alloc] initWithBoundsSize:image.size requestHandler:^NSImage *(CGSize size) {
                    (void)size;
                    return image;
                }];
            }
        }
        NSMutableDictionary *info = [@{
            MPMediaItemPropertyTitle: @(title), MPMediaItemPropertyArtist: @(author),
            MPMediaItemPropertyAlbumTitle: @(album), MPNowPlayingInfoPropertyMediaType: @(MPNowPlayingInfoMediaTypeAudio),
            MPNowPlayingInfoPropertyDefaultPlaybackRate: @(speed), MPNowPlayingInfoPropertyPlaybackRate: @(paused ? 0 : speed)
        } mutableCopy];
        if (artwork) info[MPMediaItemPropertyArtwork] = artwork;
        MPNowPlayingInfoCenter *center = MPNowPlayingInfoCenter.defaultCenter;
        center.nowPlayingInfo = info;
        center.playbackState = paused ? MPNowPlayingPlaybackStatePaused : MPNowPlayingPlaybackStatePlaying;
    }
}
