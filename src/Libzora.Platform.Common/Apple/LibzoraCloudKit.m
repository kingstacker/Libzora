#include "LibzoraContainer.h"
#import <CloudKit/CloudKit.h>
#import <CommonCrypto/CommonDigest.h>
#import <Foundation/Foundation.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

// The caller runs this synchronous bridge off the UI thread. Only an opaque
// CloudKit account digest (probe) or a JSON array of opaque object keys (list) leaves it.
typedef NS_ENUM(int, LZCKStatus) {
    LZOK = 0, LZMissing = 1, LZSignedOut = 2, LZAccountChanged = 3,
    LZTimeout = 4, LZQuota = 5, LZFailure = 6, LZThrottled = 7, LZNoZone = 8, LZConflict = 9
};

static NSString *const LZType = @"LibzoraObject";
static NSString *const LZKey = @"objectKey";
static NSString *const LZAsset = @"payload";
static NSString *const LZScope = @"spaceKey";
static NSString *const LZSnapshotKeys = @"snapshotKeys";
static NSString *const LZIndexKey = @"@snapshot-index";

static LZCKStatus LZErrorStatus(NSError *error, id item, CKRecordZoneID *zone)
{
    if (!error) return LZOK;
    if (![error.domain isEqual:CKErrorDomain]) return LZFailure;
    if (error.code == CKErrorPartialFailure) {
        // A single requested item/zone is the only case where a partial
        // failure can safely mean "missing". Never flatten a batch to empty.
        NSDictionary *errors = error.userInfo[CKPartialErrorsByItemIDKey];
        if (![errors isKindOfClass:NSDictionary.class] || errors.count != 1) return LZFailure;
        error = (item ? errors[item] : nil) ?: (zone ? errors[zone] : nil);
        if (![error isKindOfClass:NSError.class] || ![error.domain isEqual:CKErrorDomain]) return LZFailure;
    }
    switch (error.code) {
        case CKErrorNotAuthenticated: return LZSignedOut;
        case CKErrorUnknownItem: return LZMissing;
        case CKErrorZoneNotFound: return LZNoZone;
        case CKErrorQuotaExceeded: return LZQuota;
        case CKErrorServerRecordChanged:
        case CKErrorConstraintViolation: return LZConflict;
        case CKErrorRequestRateLimited:
        case CKErrorZoneBusy: return LZThrottled;
        default: return LZFailure;
    }
}

static BOOL LZValidDigest(NSString *zone, NSString *prefix)
{
    if (zone.length != prefix.length + 64 || (prefix.length && ![zone hasPrefix:prefix])) return NO;
    NSCharacterSet *hex = [NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"];
    return [[zone substringFromIndex:prefix.length] rangeOfCharacterFromSet:hex.invertedSet].location == NSNotFound;
}

static NSString *LZDigest(NSString *key)
{
    if (![key isKindOfClass:NSString.class] || !key.length) return nil;
    NSData *bytes = [key dataUsingEncoding:NSUTF8StringEncoding];
    if (!bytes || bytes.length > UINT32_MAX) return nil;
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(bytes.bytes, (CC_LONG)bytes.length, digest);
    NSMutableString *expected = [NSMutableString stringWithCapacity:64];
    for (size_t i = 0; i < sizeof digest; ++i) [expected appendFormat:@"%02x", (unsigned)digest[i]];
    return expected;
}

static BOOL LZMatches(NSString *scope, NSString *key, NSString *name)
{
    if (!scope.length || !key.length || !name.length) return NO;
    NSString *digest = LZDigest([NSString stringWithFormat:@"%@\n%@", scope, key]);
    return digest && [name isEqual:[@"obj-" stringByAppendingString:digest]];
}

static BOOL LZSnapshotKey(NSString *key, NSString *prefix)
{
    if (!prefix.length || ![key isKindOfClass:NSString.class] ||
        ![key hasPrefix:prefix] || ![key hasSuffix:@"/snapshot.bin"]) return NO;
    NSRange idRange = NSMakeRange(prefix.length, key.length - prefix.length);
    NSString *tail = [key substringWithRange:idRange];
    NSArray<NSString *> *parts = [tail componentsSeparatedByString:@"/"];
    return parts.count == 2 && [parts[1] isEqual:@"snapshot.bin"] &&
        parts[0].length == 32 && [parts[0] rangeOfCharacterFromSet:
            [NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"].invertedSet].location == NSNotFound;
}

static NSString *LZSnapshotPrefix(NSString *key)
{
    NSRange split = [key rangeOfString:@"/devices/"];
    if (split.location == NSNotFound) return nil;
    return [key substringToIndex:NSMaxRange(split)];
}

// Per-call account barrier and a single monotonic budget across every page,
// zone creation and retry. Never requeue a write after timeout/account change.
@interface LZCKCall : NSObject
@property(nonatomic, copy) NSString *expected;
@property(nonatomic) NSTimeInterval deadline;
@property(nonatomic, strong) CKContainer *container;
@property(atomic, weak) CKDatabaseOperation *active;
@property(atomic) BOOL revoked;
@end

@implementation LZCKCall
- (void)accountChanged:(NSNotification *)notification
{
    (void)notification;
    self.revoked = YES;
    [self.active cancel];
}

- (NSTimeInterval)remaining
{
    return self.deadline - NSProcessInfo.processInfo.systemUptime;
}

- (LZCKStatus)check
{
    if (self.revoked) return LZAccountChanged;
    return self.remaining > 0 ? LZOK : LZTimeout;
}

- (LZCKStatus)wait:(dispatch_semaphore_t)signal
{
    NSTimeInterval left = self.remaining;
    if (left <= 0 || dispatch_semaphore_wait(signal, dispatch_time(DISPATCH_TIME_NOW, (int64_t)(left * NSEC_PER_SEC)))) {
        [self.active cancel];
        return self.revoked ? LZAccountChanged : LZTimeout;
    }
    return [self check];
}

- (LZCKStatus)authenticate
{
    LZCKStatus status = [self check];
    if (status) return status;
    __block NSString *fingerprint = nil;
    __block LZCKStatus result = LZFailure;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    [self.container fetchUserRecordIDWithCompletionHandler:^(CKRecordID *recordID, NSError *error) {
        if (error) result = [error.domain isEqual:CKErrorDomain] && error.code == CKErrorNotAuthenticated
            ? LZSignedOut : LZFailure;
        else {
            fingerprint = LZDigest(recordID.recordName);
            if (fingerprint) result = LZOK;
        }
        dispatch_semaphore_signal(done);
    }];
    status = [self wait:done];
    if (status || result) return status ?: result;
    if (self.expected && ![self.expected isEqual:fingerprint]) return LZAccountChanged;
    self.expected = fingerprint;
    return [self check];
}

- (LZCKStatus)run:(CKDatabaseOperation *)op signal:(dispatch_semaphore_t)signal
{
    self.active = op;
    CKOperationConfiguration *config = [CKOperationConfiguration new];
    config.longLived = NO;
    config.qualityOfService = NSQualityOfServiceUserInitiated;
    config.timeoutIntervalForRequest = config.timeoutIntervalForResource = MAX(self.remaining, 0.001);
    op.configuration = config;
    LZCKStatus status = [self authenticate];
    if (status != LZOK) return status;
    [self.container.privateCloudDatabase addOperation:op];
    return [self wait:signal];
}
@end

static LZCKStatus LZProbe(CKContainer *container, LZCKCall *call)
{
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    [container accountStatusWithCompletionHandler:^(CKAccountStatus status, NSError *error) {
        if (status == CKAccountStatusNoAccount) result = LZSignedOut;
        else if (!error && status == CKAccountStatusAvailable) result = LZOK;
        dispatch_semaphore_signal(done);
    }];
    LZCKStatus status = [call wait:done];
    return status ?: result ?: [call authenticate];
}

// The private default zone works for the same signed account where custom
// zone operations fail. A direct, versioned index read avoids stale queries.
static CKRecordID *LZIndexID(NSString *scope, CKRecordZoneID *zone)
{
    return [[CKRecordID alloc] initWithRecordName:[@"idx-" stringByAppendingString:LZDigest(scope)] zoneID:zone];
}

static LZCKStatus LZReadIndex(LZCKCall *call, NSString *scope, NSString *prefix, CKRecordZoneID *zone,
                             CKRecord **outRecord)
{
    CKRecordID *rid = LZIndexID(scope, zone);
    CKFetchRecordsOperation *op = [[CKFetchRecordsOperation alloc] initWithRecordIDs:@[rid]];
    op.desiredKeys = @[LZScope, LZKey, LZSnapshotKeys];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    __block CKRecord *found = nil;
    op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
        if (error) result = LZErrorStatus(error, rid, zone);
        else {
            CKRecord *record = records[rid];
            id keys = record[LZSnapshotKeys];
            if ([record.recordID isEqual:rid] && [record.recordType isEqual:LZType] &&
                [scope isEqual:record[LZScope]] && [LZIndexKey isEqual:record[LZKey]] &&
                [keys isKindOfClass:NSArray.class] && [keys count] <= 1024) {
                BOOL valid = YES;
                for (NSString *key in keys) if (!LZSnapshotKey(key, prefix)) { valid = NO; break; }
                if (valid) { found = record; result = LZOK; }
            }
        }
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    if (!result && outRecord) *outRecord = found;
    return result;
}

static LZCKStatus LZList(LZCKCall *call, NSString *scope, NSString *prefix, CKRecordZoneID *zone, char **value)
{
    CKRecord *record = nil;
    LZCKStatus status = LZReadIndex(call, scope, prefix, zone, &record);
    if (status == LZMissing) return LZNoZone; // Exact missing index; not an empty query.
    if (status) return status;
    NSData *json = [NSJSONSerialization dataWithJSONObject:record[LZSnapshotKeys] options:0 error:NULL];
    NSString *keys = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : nil;
    status = [call check];
    if (status || !keys) return status ?: LZFailure;
    *value = strdup(keys.UTF8String);
    return *value ? LZOK : LZFailure;
}

// A CKAsset URL is short-lived. Copy it in the fetch completion to a private
// descriptor, never to the caller's destination. Timeout unlinks the staging
// name even if a late callback still owns the descriptor.
static LZCKStatus LZCopyAsset(LZCKCall *call, CKAsset *asset, NSFileHandle *stage)
{
    if (![asset isKindOfClass:CKAsset.class] || !asset.fileURL.isFileURL || !stage) return LZFailure;
    int input = open(asset.fileURL.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (input < 0) return LZFailure;
    struct stat info;
    LZCKStatus status = LZFailure;
    if (!fstat(input, &info) && S_ISREG(info.st_mode)) {
        uint8_t buffer[64 * 1024];
        off_t total = 0;
        for (;;) {
            status = [call check];
            if (status) break;
            ssize_t count = read(input, buffer, sizeof buffer);
            if (count < 0 && errno == EINTR) continue;
            if (count <= 0) {
                status = count == 0 && total == info.st_size ? LZOK : LZFailure;
                break;
            }
            for (ssize_t offset = 0; offset < count;) {
                ssize_t written = write(stage.fileDescriptor, buffer + offset, (size_t)(count - offset));
                if (written < 0 && errno == EINTR) continue;
                if (written <= 0) { status = LZFailure; break; }
                offset += written;
            }
            if (status) break;
            total += count;
        }
    }
    close(input);
    return status;
}

static LZCKStatus LZFetch(LZCKCall *call, CKRecordID *rid, NSString *scope, NSString *key, NSString *path)
{
    NSString *stagingPath = nil;
    NSFileHandle *stage = nil;
    if (path) {
        stagingPath = [path stringByAppendingFormat:@".%@.part", NSUUID.UUID.UUIDString];
        int fd = open(stagingPath.fileSystemRepresentation,
                      O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW | O_WRONLY, 0600);
        if (fd < 0) return LZFailure;
        stage = [[NSFileHandle alloc] initWithFileDescriptor:fd closeOnDealloc:YES];
    }
    @try {
        CKFetchRecordsOperation *op = [[CKFetchRecordsOperation alloc] initWithRecordIDs:@[rid]];
        op.desiredKeys = path ? @[LZScope, LZKey, LZAsset] : @[LZScope, LZKey];
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block LZCKStatus result = LZFailure;
        op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
            @try {
                CKRecord *record = records[rid];
                if (error) result = LZErrorStatus(error, rid, rid.zoneID);
                else if ([record.recordID isEqual:rid] && [record.recordType isEqual:LZType] &&
                         [scope isEqual:record[LZScope]] && [key isEqual:record[LZKey]]) {
                    result = path ? LZCopyAsset(call, record[LZAsset], stage) : LZOK;
                }
            } @catch (__unused NSException *e) { result = LZFailure; }
            dispatch_semaphore_signal(done);
        };
        LZCKStatus status = [call run:op signal:done];
        if (status) return status;
        if (result) return result == LZNoZone ? LZFailure : result;
        if (!path) return LZOK;
        [stage closeFile];
        status = [call check];
        if (status) return status;
        if (renamex_np(stagingPath.fileSystemRepresentation, path.fileSystemRepresentation, RENAME_EXCL))
            return LZFailure;
        stagingPath = nil;
        return LZOK;
    } @finally {
        if (stagingPath) unlink(stagingPath.fileSystemRepresentation);
    }
}

static LZCKStatus LZModify(LZCKCall *call, CKRecordID *rid, CKRecord *record, CKRecordSavePolicy policy)
{
    CKModifyRecordsOperation *op = [[CKModifyRecordsOperation alloc]
        initWithRecordsToSave:record ? @[record] : nil recordIDsToDelete:record ? nil : @[rid]];
    op.savePolicy = policy;
    // The default zone does not support multi-record atomic operations; each
    // request writes exactly one record and a change tag protects index edits.
    op.atomic = NO;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    op.modifyRecordsCompletionBlock = ^(NSArray<CKRecord *> *saved, NSArray<CKRecordID *> *removed, NSError *error) {
        if (error) result = LZErrorStatus(error, rid, rid.zoneID);
        else if (record ? [saved.firstObject.recordID isEqual:rid] : [removed.firstObject isEqual:rid])
            result = LZOK;
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    if (!record && result == LZMissing) return LZOK;
    return result;
}

static LZCKStatus LZPublishSnapshotKey(LZCKCall *call, NSString *scope, NSString *key, NSString *prefix,
                                       CKRecordZoneID *zone)
{
    CKRecordID *rid = LZIndexID(scope, zone);
    for (int attempt = 0; attempt < 5; attempt++) {
        CKRecord *index = nil;
        LZCKStatus status = LZReadIndex(call, scope, prefix, zone, &index);
        if (status == LZMissing) {
            index = [[CKRecord alloc] initWithRecordType:LZType recordID:rid];
            index[LZKey] = LZIndexKey;
            index[LZScope] = scope;
        } else if (status) return status;

        NSArray<NSString *> *keys = index[LZSnapshotKeys] ?: @[];
        if ([keys containsObject:key]) return LZOK;
        if (keys.count >= 1024) return LZFailure;
        index[LZSnapshotKeys] = [keys arrayByAddingObject:key];
        status = LZModify(call, rid, index, CKRecordSaveIfServerRecordUnchanged);
        if (status != LZConflict) return status;
    }
    return LZThrottled;
}

static LZCKStatus LZPut(LZCKCall *call, CKRecordID *rid, NSString *scope, NSString *key, NSString *path)
{
    struct stat st;
    if (lstat(path.fileSystemRepresentation, &st) || !S_ISREG(st.st_mode)) return LZFailure;
    NSString *prefix = LZSnapshotPrefix(key);
    BOOL isSnapshot = prefix && LZSnapshotKey(key, prefix);
    if (prefix && !isSnapshot) return LZFailure;
    CKRecord *record = [[CKRecord alloc] initWithRecordType:LZType recordID:rid];
    record[LZScope] = scope;
    record[LZKey] = key;
    record[LZAsset] = [[CKAsset alloc] initWithFileURL:[NSURL fileURLWithPath:path isDirectory:NO]];
    LZCKStatus status = LZModify(call, rid, record, CKRecordSaveAllKeys);
    // Publish only after the complete authenticated snapshot is on CloudKit.
    // If registration fails, fail the run; a retry uses the same record ID.
    if (!status && isSnapshot) status = LZPublishSnapshotKey(call, scope, key, prefix, rid.zoneID);
    return status;
}

// Required for actions 2-5: "obj-" + SHA256(scope + LF + key).
// 0 account, 1 list device snapshots, 2 exists, 3 download, 4 upsert,
// 5 delete a non-snapshot object, 6 check the exact snapshot index.
__attribute__((visibility("default")))
int lz_cloudkit_call(const char *container, const char *zone, int action, const char *recordName,
                     const char *key, const char *path, const char *expectedAccount,
                     double timeout, char **value)
{
    if (!value) return LZFailure;
    *value = NULL;
    if (!container || strcmp(container, LZ_ICLOUD_CONTAINER) ||
        action < 0 || action > 6 || !isfinite(timeout) || timeout <= 0) return LZFailure;
    @autoreleasepool { @try {
        if (@available(macOS 12.0, iOS 15.0, *)) {
            LZCKCall *call = [LZCKCall new];
            call.deadline = NSProcessInfo.processInfo.systemUptime + MIN(timeout, 86400.0);
            if (action != 0) {
                NSString *name = zone ? [NSString stringWithUTF8String:zone] : nil;
                call.expected = expectedAccount ? [NSString stringWithUTF8String:expectedAccount] : nil;
                if (!LZValidDigest(name, @"lz-sync-v1-") || !LZValidDigest(call.expected, @"")) return LZFailure;
            }
            [NSNotificationCenter.defaultCenter addObserver:call selector:@selector(accountChanged:)
                                                      name:CKAccountChangedNotification object:nil];
            @try {
                call.container = [CKContainer containerWithIdentifier:[NSString stringWithUTF8String:container]];
                if (!action) {
                    LZCKStatus status = LZProbe(call.container, call);
                    if (status) return status;
                    *value = strdup(call.expected.UTF8String);
                    return *value ? LZOK : LZFailure;
                }
                CKRecordZoneID *zoneID = CKRecordZone.defaultRecordZone.zoneID;
                NSString *scope = [NSString stringWithUTF8String:zone];
                NSString *logical = key ? [NSString stringWithUTF8String:key] : nil;
                if (action == 6 || action == 1) {
                    if (!logical.length || ![logical hasSuffix:@"/devices/"]) return LZFailure;
                    if (action == 6) {
                        LZCKStatus status = LZReadIndex(call, scope, logical, zoneID, NULL);
                        return status == LZMissing ? LZNoZone : status;
                    }
                    return LZList(call, scope, logical, zoneID, value);
                }
                NSString *name = recordName ? [NSString stringWithUTF8String:recordName] : nil;
                if (!LZMatches(scope, logical, name)) return LZFailure;
                CKRecordID *rid = [[CKRecordID alloc] initWithRecordName:name zoneID:zoneID];
                NSString *local = nil;
                if (action == 3 || action == 4) {
                    local = path ? [NSString stringWithUTF8String:path] : nil;
                    if (!local.isAbsolutePath) return LZFailure;
                }
                if (action == 2 || action == 3) return LZFetch(call, rid, scope, logical, local);
                if (action == 4) return LZPut(call, rid, scope, logical, local);
                // The engine disables retired snapshots and garbage collection.
                // Do not allow a deletion to make an indexed snapshot dangling.
                if (LZSnapshotPrefix(logical)) return LZFailure;
                return LZModify(call, rid, nil, CKRecordSaveIfServerRecordUnchanged);
            } @finally {
                [NSNotificationCenter.defaultCenter removeObserver:call];
            }
        }
        return LZFailure;
    } @catch (__unused NSException *exception) { return LZFailure; } }
}
