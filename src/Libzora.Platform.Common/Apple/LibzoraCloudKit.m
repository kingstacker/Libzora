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
    LZTimeout = 4, LZQuota = 5, LZFailure = 6, LZThrottled = 7, LZNoZone = 8
};

static NSString *const LZType = @"LibzoraObject";
static NSString *const LZKey = @"objectKey";
static NSString *const LZAsset = @"payload";

static LZCKStatus LZErrorStatus(NSError *error, id item, CKRecordZoneID *zone)
{
    if (!error) return LZOK;
    if (![error.domain isEqual:CKErrorDomain]) return LZFailure;
    if (error.code == CKErrorPartialFailure) {
        // A single requested item/zone is the only case where a partial
        // failure can safely mean "missing". Never flatten a batch to empty.
        NSDictionary *errors = error.userInfo[CKPartialErrorsByItemIDKey];
        if (![errors isKindOfClass:NSDictionary.class] || errors.count != 1) return LZFailure;
        error = errors[item] ?: errors[zone];
        if (![error isKindOfClass:NSError.class] || ![error.domain isEqual:CKErrorDomain]) return LZFailure;
    }
    switch (error.code) {
        case CKErrorNotAuthenticated: return LZSignedOut;
        case CKErrorUnknownItem: return LZMissing;
        case CKErrorZoneNotFound: return LZNoZone;
        case CKErrorQuotaExceeded: return LZQuota;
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

static BOOL LZMatches(NSString *key, NSString *name)
{
    NSString *digest = LZDigest(key);
    return digest && [name isEqual:[@"obj-" stringByAppendingString:digest]];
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

// Distinguish an absent private zone from an unavailable or uninitialized
// changes endpoint. An empty dictionary or a server rejection is not absence.
static LZCKStatus LZZoneStatus(LZCKCall *call, CKRecordZoneID *zone)
{
    CKFetchRecordZonesOperation *op = [[CKFetchRecordZonesOperation alloc] initWithRecordZoneIDs:@[zone]];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    op.fetchRecordZonesCompletionBlock = ^(NSDictionary<CKRecordZoneID *, CKRecordZone *> *zones, NSError *error) {
        if (error && !zones.count) result = LZErrorStatus(error, zone, zone);
        else if (!error && zones.count == 1 && [zones[zone].zoneID isEqual:zone]) result = LZOK;
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    return result == LZMissing ? LZFailure : result;
}


static LZCKStatus LZList(LZCKCall *call, CKRecordZoneID *zone, char **value) API_AVAILABLE(macos(12.0), ios(15.0))
{
    LZCKStatus initial = LZZoneStatus(call, zone);
    if (initial) return initial;
    NSMutableDictionary<NSString *, NSString *> *live = [NSMutableDictionary dictionary];
    CKServerChangeToken *token = nil;
    do {
        // CloudKit serializes per-record, per-zone and final callbacks for each
        // operation. Only consume a page once its final completion succeeds.
        CKFetchRecordZoneChangesConfiguration *config = [CKFetchRecordZoneChangesConfiguration new];
        config.previousServerChangeToken = token;
        config.desiredKeys = @[LZKey];
        config.resultsLimit = 256;
        CKFetchRecordZoneChangesOperation *op = [[CKFetchRecordZoneChangesOperation alloc]
            initWithRecordZoneIDs:@[zone] configurationsByRecordZoneID:@{zone:config}];
        op.fetchAllChanges = NO;
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block BOOL invalid = NO, completed = NO, more = NO;
        __block CKServerChangeToken *next = nil;
        __block LZCKStatus zoneResult = LZFailure, operationResult = LZFailure;
        op.recordWasChangedBlock = ^(CKRecordID *rid, CKRecord *record, NSError *error) {
            if (error || ![rid.zoneID isEqual:zone] || ![record.recordID isEqual:rid] ||
                ![record.recordType isEqual:LZType] || !LZMatches(record[LZKey], rid.recordName)) {
                invalid = YES;
                return;
            }
            live[rid.recordName] = record[LZKey];
        };
        op.recordWithIDWasDeletedBlock = ^(CKRecordID *rid, CKRecordType type) {
            if (![rid.zoneID isEqual:zone] || ![type isEqual:LZType]) invalid = YES;
            else [live removeObjectForKey:rid.recordName];
        };
        op.recordZoneFetchCompletionBlock = ^(CKRecordZoneID *z, CKServerChangeToken *t,
                                               NSData *client, BOOL pending, NSError *error) {
            (void)client;
            if (completed || ![z isEqual:zone]) invalid = YES;
            completed = YES;
            zoneResult = LZErrorStatus(error, zone, zone);
            next = t;
            more = pending;
        };
        op.fetchRecordZoneChangesCompletionBlock = ^(NSError *error) {
            operationResult = LZErrorStatus(error, zone, zone);
            dispatch_semaphore_signal(done);
        };
        LZCKStatus status = [call run:op signal:done];
        if (status) return status;
        if (invalid) return LZFailure;
        // Once seen, a disappearing zone invalidates this entire snapshot.
        if (operationResult == LZNoZone || zoneResult == LZNoZone ||
            operationResult == LZMissing || zoneResult == LZMissing) return LZFailure;
        if (operationResult || zoneResult || !completed) return operationResult ?: zoneResult ?: LZFailure;
        if (!more) break;
        if (!next || [next isEqual:token]) return LZFailure;
        token = next;
    } while (YES);
    NSData *json = [NSJSONSerialization dataWithJSONObject:live.allValues options:0 error:NULL];
    NSString *keys = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : nil;
    LZCKStatus status = [call check];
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

static LZCKStatus LZFetch(LZCKCall *call, CKRecordID *rid, NSString *key, NSString *path)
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
        op.desiredKeys = path ? @[LZKey, LZAsset] : @[LZKey];
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block LZCKStatus result = LZFailure;
        op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
            @try {
                CKRecord *record = records[rid];
                if (error) result = LZErrorStatus(error, rid, rid.zoneID);
                else if ([record.recordID isEqual:rid] && [record.recordType isEqual:LZType] &&
                         [key isEqual:record[LZKey]]) {
                    result = path ? LZCopyAsset(call, record[LZAsset], stage) : LZOK;
                }
            } @catch (__unused NSException *e) { result = LZFailure; }
            dispatch_semaphore_signal(done);
        };
        LZCKStatus status = [call run:op signal:done];
        if (status) return status;
        if (result) return result == LZNoZone ? LZMissing : result;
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

static LZCKStatus LZSaveZone(LZCKCall *call, CKRecordZoneID *zone)
{
    CKRecordZone *custom = [[CKRecordZone alloc] initWithZoneID:zone];
    CKModifyRecordZonesOperation *op = [[CKModifyRecordZonesOperation alloc]
        initWithRecordZonesToSave:@[custom] recordZoneIDsToDelete:nil];
    __block LZCKStatus result = LZFailure;
    __block BOOL conflict = NO;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    op.modifyRecordZonesCompletionBlock = ^(NSArray<CKRecordZone *> *saved, NSArray *deleted, NSError *error) {
        (void)deleted;
        if (error) {
            result = LZErrorStatus(error, zone, zone);
            NSError *specific = error;
            if ([error.domain isEqual:CKErrorDomain] && error.code == CKErrorPartialFailure) {
                NSDictionary *errors = error.userInfo[CKPartialErrorsByItemIDKey];
                specific = [errors isKindOfClass:NSDictionary.class] && errors.count == 1 ? errors[zone] : nil;
            }
            conflict = [specific isKindOfClass:NSError.class] && [specific.domain isEqual:CKErrorDomain] &&
                (specific.code == CKErrorServerRecordChanged || specific.code == CKErrorConstraintViolation);
        } else if ([saved.firstObject.zoneID isEqual:zone]) result = LZOK;
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    // A concurrent first put can create the same zone. Confirm an actual
    // conflict by re-reading only that zone. Never retry rejection/deletion.
    return conflict ? LZZoneStatus(call, zone) : result;
}

static LZCKStatus LZModify(LZCKCall *call, CKRecordID *rid, NSString *key, NSString *path)
{
    CKRecord *record = nil;
    if (path) {
        struct stat st;
        if (lstat(path.fileSystemRepresentation, &st) || !S_ISREG(st.st_mode)) return LZFailure;
        record = [[CKRecord alloc] initWithRecordType:LZType recordID:rid];
        record[LZKey] = key;
        record[LZAsset] = [[CKAsset alloc] initWithFileURL:[NSURL fileURLWithPath:path isDirectory:NO]];
    }
    CKModifyRecordsOperation *op = [[CKModifyRecordsOperation alloc]
        initWithRecordsToSave:record ? @[record] : nil recordIDsToDelete:record ? nil : @[rid]];
    op.savePolicy = CKRecordSaveAllKeys;
    op.atomic = YES;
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
    if (!path && (result == LZMissing || result == LZNoZone)) return LZOK;
    return result;
}

// Required for actions 2-5: deterministic "obj-" + SHA256(UTF8(key)).
// 0 account, 1 list, 2 exists, 3 download, 4 upsert, 5 delete, 6 check exact zone.
__attribute__((visibility("default")))
int lz_cloudkit_call(const char *container, const char *zone, int action, const char *recordName,
                     const char *key, const char *path, const char *expectedAccount,
                     double timeout, char **value)
{
    if (!value) return LZFailure;
    *value = NULL;
    if (!container || strcmp(container, "iCloud.com.kingstacker.libzora") ||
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
                CKRecordZoneID *zoneID = [[CKRecordZoneID alloc]
                    initWithZoneName:[NSString stringWithUTF8String:zone] ownerName:CKCurrentUserDefaultName];
                if (action == 6) return LZZoneStatus(call, zoneID);
                if (action == 1) return LZList(call, zoneID, value);
                NSString *logical = key ? [NSString stringWithUTF8String:key] : nil;
                NSString *name = recordName ? [NSString stringWithUTF8String:recordName] : nil;
                if (!LZMatches(logical, name)) return LZFailure;
                CKRecordID *rid = [[CKRecordID alloc] initWithRecordName:name zoneID:zoneID];
                NSString *local = nil;
                if (action == 3 || action == 4) {
                    local = path ? [NSString stringWithUTF8String:path] : nil;
                    if (!local.isAbsolutePath) return LZFailure;
                }
                if (action == 2 || action == 3) return LZFetch(call, rid, logical, local);
                if (action == 4) {
                    LZCKStatus zoneStatus = LZZoneStatus(call, zoneID);
                    if (zoneStatus == LZNoZone) zoneStatus = LZSaveZone(call, zoneID);
                    if (zoneStatus) return zoneStatus == LZNoZone || zoneStatus == LZMissing
                        ? LZFailure : zoneStatus;
                }
                LZCKStatus status = LZModify(call, rid, logical, local);
                return status == LZNoZone || status == LZMissing ? LZFailure : status;
            } @finally {
                [NSNotificationCenter.defaultCenter removeObserver:call];
            }
        }
        return LZFailure;
    } @catch (__unused NSException *exception) { return LZFailure; } }
}
