// Deterministic NSFileCoordinator callbacks over temporary, non-ubiquitous files.
// No entitlements, real cloud containers, identity tokens or signed app required.
#import <Foundation/Foundation.h>
#include <sys/stat.h>
#include <errno.h>
#include <assert.h>

typedef enum { Normal, NoAnchor, OtherVolume, OtherInode, UnknownLeaf, OtherItem } Fault;
static Fault fault;
static int ProbeStat(const char *path, struct stat *value, BOOL follow)
{
    const BOOL anchor = strcmp(path, "/private/var") == 0;
    if (anchor && fault == NoAnchor) { errno = EACCES; return -1; }
    if (!anchor && fault == UnknownLeaf && strncmp(path, "/private/var/", 13) == 0) {
        errno = EACCES;
        return -1;
    }
    int result = follow ? stat(path, value) : lstat(path, value);
    if (!result && anchor && fault == OtherVolume) value->st_dev ^= 1;
    if (!result && anchor && fault == OtherInode) value->st_ino ^= 1;
    if (!result && !anchor && fault == OtherItem && strncmp(path, "/private/var/", 13) == 0)
        value->st_ino ^= 1;
    return result;
}

#define stat(p, result) ProbeStat(p, result, YES)
#define lstat(p, result) ProbeStat(p, result, NO)
#import "../../../src/Libzora.Platform.Common/Apple/LibzoraICloud.m"
#undef lstat
#undef stat

@interface FixtureCoordinator : NSFileCoordinator
@property(nonatomic, strong) NSURL *returnedURL;
@end

@implementation FixtureCoordinator
- (void)coordinateReadingItemAtURL:(NSURL *)url options:(NSFileCoordinatorReadingOptions)options
                             error:(NSError **)error byAccessor:(void (NS_NOESCAPE ^)(NSURL *))reader
{
    reader(self.returnedURL);
}
- (void)coordinateWritingItemAtURL:(NSURL *)url options:(NSFileCoordinatorWritingOptions)options
                             error:(NSError **)error byAccessor:(void (NS_NOESCAPE ^)(NSURL *))writer
{
    writer(self.returnedURL);
}
@end

static int observed(void *context, const char *path)
{
    assert(strcmp(context, path) == 0);
    return 0;
}

static int checks;
static void check(NSString *request, NSString *reply, int access, BOOL alias)
{
    FixtureCoordinator *fixture = [[FixtureCoordinator alloc] initWithFilePresenter:nil];
    fixture.returnedURL = [NSURL fileURLWithPath:reply];
    assert(LZSameVarItem(request.UTF8String, reply.UTF8String) == alias);
    char *failure = NULL;
    NSString *expected = alias ? request : reply;
    int status = lz_icloud_coordinate((__bridge void *)fixture, request.UTF8String, access, observed,
                                      (void *)expected.UTF8String, &failure);
    assert(status == 0 && !failure);
    ++checks;
}

int main(void)
{
    @autoreleasepool {
        char temp[] = "/var/tmp/libzora-icloud-alias-XXXXXX";
        assert(mkdtemp(temp));
        NSString *base = [NSString stringWithUTF8String:temp];
        NSFileManager *files = NSFileManager.defaultManager;
        @try {
            NSString *root = [base stringByAppendingPathComponent:@"Documents/Scope"];
            NSString *folder = [root stringByAppendingPathComponent:@"region-a"];
            assert([files createDirectoryAtPath:folder withIntermediateDirectories:YES attributes:nil error:NULL]);
            NSString *item = [folder stringByAppendingPathComponent:@"book.bin"];
            assert([files createFileAtPath:item contents:[NSData data] attributes:nil]);
            NSString *fresh = [folder stringByAppendingPathComponent:@"new.bin"];
            NSString *alias = [@"/private" stringByAppendingString:item];
            for (NSString *path in @[root, item, fresh]) {
                NSString *other = [@"/private" stringByAppendingString:path];
                const int first = path == fresh ? 1 : 0;
                const int last = path == root ? 0 : path == fresh ? 1 : 2;
                for (int access = first; access <= last; access++) {
                    check(path, other, access, YES);
                    check(other, path, access, YES);
                }
            }
            check(item, item, 0, NO);
            check(item, [alias stringByReplacingOccurrencesOfString:@"region-a" withString:@"region-b"], 2, NO);
            check(item, [alias stringByReplacingOccurrencesOfString:@"book.bin" withString:@"Book.bin"], 1, NO);
            check(item, [alias stringByAppendingPathComponent:@"additional"], 0, NO);
            check(item, [alias stringByReplacingOccurrencesOfString:@"/Scope/" withString:@"/Scope2/"], 1, NO);
            check(item, [alias stringByReplacingOccurrencesOfString:@"/private/var/" withString:@"/private/var2/"], 0, NO);
            assert(!LZSameVarItem("/var/tmp/./name", "/private/var/tmp/./name"));
            assert(!LZSameVarItem("/var/tmp/../name", "/private/var/tmp/../name"));
            assert(!LZSameVarItem("/var/tmp//name", "/private/var/tmp//name"));
            assert(!LZSameVarItem("/var/tmp/a\xCC\x81", "/private/var/tmp/\xC3\xA1"));
            for (fault = NoAnchor; fault <= OtherItem; ++fault) check(item, alias, 2, NO);
            fault = Normal;
            NSString *link = [root stringByAppendingPathComponent:@"link"];
            assert([files createSymbolicLinkAtPath:link withDestinationPath:item error:NULL]);
            check(link, [@"/private" stringByAppendingString:link], 0, NO);
            NSString *dirLink = [root stringByAppendingPathComponent:@"dir-link"];
            assert([files createSymbolicLinkAtPath:dirLink withDestinationPath:folder error:NULL]);
            NSString *viaLink = [dirLink stringByAppendingPathComponent:@"missing"];
            check(viaLink, [@"/private" stringByAppendingString:viaLink], 1, NO);
            viaLink = [dirLink stringByAppendingPathComponent:@"book.bin"];
            check(viaLink, [@"/private" stringByAppendingString:viaLink], 2, NO);
            printf("PASS: %d coordinator callbacks and 4 malformed/Unicode path comparisons.\n", checks);
        } @finally {
            assert([files removeItemAtPath:base error:NULL]);
        }
    }
    return 0;
}
