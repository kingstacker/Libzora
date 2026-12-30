#include "LibzoraContainer.h"
#include "LibzoraCloudKitManifest.h"
#import <CloudKit/CloudKit.h>
#import <Foundation/Foundation.h>
#include <errno.h>
#include <fcntl.h>
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

// CloudKit V2 bridge: private custom atomic zone + same-zone atomic manifest
// ("ctrl-v2") + exact record reads and verified atomic batch deletion.
typedef NS_ENUM(int, LZCKStatus) {
    LZOK = 0, LZMissing = 1, LZSignedOut = 2, LZAccountChanged = 3,
    LZTimeout = 4, LZQuota = 5, LZFailure = 6, LZThrottled = 7, LZNoZone = 8, LZConflict = 9,
    LZReferenceMissing = 10
};

static NSString *const LZType = @"LibzoraObject";
static NSString *const LZKey = @"objectKey";
static NSString *const LZAsset = @"payload";
static NSString *const LZScope = @"spaceKey";
static NSString *const LZManifestRecordName = @"ctrl-v2";
static NSString *const LZManifestKey = @"@v2-manifest";
static const int LZMaxAtomicConflictRetries = 8;

static LZCKStatus LZMapCKError(NSError *error)
{
    if (!error) return LZOK;
    if (![error.domain isEqual:CKErrorDomain]) return LZFailure;
    switch (error.code) {
        case CKErrorNotAuthenticated: return LZSignedOut;
        case CKErrorUnknownItem: return LZMissing;
        case CKErrorZoneNotFound:
        case CKErrorUserDeletedZone: return LZNoZone;
        case CKErrorQuotaExceeded: return LZQuota;
        case CKErrorServerRecordChanged:
        case CKErrorConstraintViolation: return LZConflict;
        case CKErrorRequestRateLimited:
        case CKErrorZoneBusy: return LZThrottled;
        default: return LZFailure;
    }
}

static LZCKStatus LZErrorStatus(NSError *error, id item, CKRecordZoneID *zone)
{
    if (!error) return LZOK;
    if (![error.domain isEqual:CKErrorDomain]) return LZFailure;
    if (error.code == CKErrorPartialFailure) {
        NSDictionary *errors = error.userInfo[CKPartialErrorsByItemIDKey];
        if (![errors isKindOfClass:NSDictionary.class] || !errors.count) return LZFailure;
        if (item && errors[item]) return LZErrorStatus(errors[item], nil, nil);
        if (zone && errors[zone]) return LZErrorStatus(errors[zone], nil, nil);
        LZCKStatus aggregated = LZOK;
        for (id key in errors) {
            NSError *sub = errors[key];
            if (![sub isKindOfClass:NSError.class]) return LZFailure;
            if ([sub.domain isEqual:CKErrorDomain] && sub.code == CKErrorBatchRequestFailed) continue;
            LZCKStatus mapped = LZMapCKError(sub);
            if (mapped == LZSignedOut || mapped == LZAccountChanged) return mapped;
            if (mapped == LZQuota) return mapped;
            if (mapped == LZConflict) aggregated = LZConflict;
            else if (mapped == LZNoZone && aggregated == LZOK) aggregated = LZNoZone;
            else if (mapped == LZThrottled && aggregated == LZOK) aggregated = LZThrottled;
            else if (mapped != LZOK && aggregated != LZConflict) aggregated = LZFailure;
        }
        return aggregated == LZOK ? LZFailure : aggregated;
    }
    return LZMapCKError(error);
}

static BOOL LZCheckRecord(CKRecord *record, CKRecordID *expectedID, NSString *scope, NSString *expectedKey)
{
    if (![record isKindOfClass:CKRecord.class] || ![record.recordID isEqual:expectedID]) return NO;
    if (![record.recordType isEqual:LZType]) return NO;
    if (![scope isEqual:record[LZScope]]) return NO;
    if (expectedKey && ![expectedKey isEqual:record[LZKey]]) return NO;
    return YES;
}

// Per-call account barrier and a single monotonic budget across every operation
// and conflict retry. Never requeue a write after timeout/account change.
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

static LZCKStatus LZVerifyAtomicZone(LZCKCall *call, CKRecordZoneID *zoneID)
{
    CKFetchRecordZonesOperation *op = [[CKFetchRecordZonesOperation alloc] initWithRecordZoneIDs:@[zoneID]];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    op.fetchRecordZonesCompletionBlock = ^(NSDictionary<CKRecordZoneID *, CKRecordZone *> *zones, NSError *error) {
        if (error) {
            result = LZErrorStatus(error, nil, zoneID);
        } else {
            CKRecordZone *zone = zones[zoneID];
            if (!zone || ![zone.zoneID isEqual:zoneID]) result = LZNoZone;
            else if ((zone.capabilities & CKRecordZoneCapabilityAtomic) == 0) result = LZFailure;
            else result = LZOK;
        }
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    return status ?: result;
}

static LZCKStatus LZEnsureAtomicZone(LZCKCall *call, CKRecordZoneID *zoneID)
{
    LZCKStatus status = LZVerifyAtomicZone(call, zoneID);
    if (status != LZNoZone) return status;

    CKRecordZone *zone = [[CKRecordZone alloc] initWithZoneID:zoneID];
    CKModifyRecordZonesOperation *op = [[CKModifyRecordZonesOperation alloc] initWithRecordZonesToSave:@[zone]
                                                                               recordZoneIDsToDelete:nil];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    op.modifyRecordZonesCompletionBlock = ^(NSArray<CKRecordZone *> *saved, NSArray<CKRecordZoneID *> *deleted, NSError *error) {
        (void)deleted;
        if (error) {
            result = LZErrorStatus(error, nil, zoneID);
        } else if (saved.count == 1 && [saved.firstObject.zoneID isEqual:zoneID]) {
            result = LZOK;
        }
        dispatch_semaphore_signal(done);
    };
    status = [call run:op signal:done];
    if (status || result) return status ?: result;
    return LZVerifyAtomicZone(call, zoneID);
}

static LZCKStatus LZReadAssetBytes(LZCKCall *call, CKAsset *asset, NSUInteger maxBytes, NSData **outData)
{
    if (![asset isKindOfClass:CKAsset.class] || !asset.fileURL.isFileURL || !outData) return LZFailure;
    int input = open(asset.fileURL.fileSystemRepresentation, O_RDONLY | O_NOFOLLOW | O_CLOEXEC);
    if (input < 0) return LZFailure;
    struct stat info;
    LZCKStatus status = LZFailure;
    NSMutableData *bufferData = nil;
    if (!fstat(input, &info) && S_ISREG(info.st_mode) && info.st_size >= 0 && (uint64_t)info.st_size <= maxBytes) {
        bufferData = [NSMutableData dataWithCapacity:(NSUInteger)info.st_size];
        uint8_t chunk[64 * 1024];
        off_t total = 0;
        for (;;) {
            status = [call check];
            if (status) break;
            ssize_t count = read(input, chunk, sizeof chunk);
            if (count < 0 && errno == EINTR) continue;
            if (count < 0) { status = LZFailure; break; }
            if (count == 0) {
                status = total == info.st_size ? LZOK : LZFailure;
                break;
            }
            if ((uint64_t)total + (uint64_t)count > maxBytes) { status = LZFailure; break; }
            [bufferData appendBytes:chunk length:(NSUInteger)count];
            total += count;
        }
    }
    close(input);
    if (status == LZOK) *outData = bufferData;
    return status;
}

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

static LZCKStatus LZWriteTempAssetFile(NSData *bytes, NSString **outTempPath)
{
    if (!bytes.length || !outTempPath) return LZFailure;
    NSString *tempPath = [NSTemporaryDirectory() stringByAppendingPathComponent:
        [NSString stringWithFormat:@"lz-ck-v2-%@.bin", NSUUID.UUID.UUIDString]];
    int fd = open(tempPath.fileSystemRepresentation,
                  O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW | O_WRONLY, 0600);
    if (fd < 0) return LZFailure;
    const uint8_t *raw = (const uint8_t *)bytes.bytes;
    size_t remaining = bytes.length;
    size_t offset = 0;
    LZCKStatus status = LZOK;
    while (offset < remaining) {
        ssize_t written = write(fd, raw + offset, remaining - offset);
        if (written < 0 && errno == EINTR) continue;
        if (written <= 0) { status = LZFailure; break; }
        offset += (size_t)written;
    }
    if (close(fd) != 0) status = LZFailure;
    if (status != LZOK) {
        unlink(tempPath.fileSystemRepresentation);
        return status;
    }
    *outTempPath = tempPath;
    return LZOK;
}

static CKRecordID *LZManifestID(CKRecordZoneID *zoneID)
{
    return [[CKRecordID alloc] initWithRecordName:LZManifestRecordName zoneID:zoneID];
}

static LZCKStatus LZReadManifest(LZCKCall *call, NSString *scope, CKRecordZoneID *zoneID,
                                 CKRecord **outRecord, int64_t *outRev,
                                 NSMutableDictionary<NSString *, NSDictionary *> **outObjects)
{
    CKRecordID *rid = LZManifestID(zoneID);
    CKFetchRecordsOperation *op = [[CKFetchRecordsOperation alloc] initWithRecordIDs:@[rid]];
    op.desiredKeys = @[LZScope, LZKey, LZAsset];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    __block CKRecord *found = nil;
    __block int64_t parsedRev = 0;
    __block NSMutableDictionary<NSString *, NSDictionary *> *parsedObjects = nil;
    op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
        @try {
            if (error) {
                result = LZErrorStatus(error, rid, zoneID);
            } else {
                CKRecord *record = records[rid];
                if (LZCheckRecord(record, rid, scope, LZManifestKey) && record.recordChangeTag.length > 0) {
                    NSData *bytes = nil;
                    LZCKStatus readStatus = LZReadAssetBytes(call, record[LZAsset], LZManifestMaxBytes, &bytes);
                    if (readStatus == LZOK && LZParseManifestData(bytes, scope, &parsedRev, &parsedObjects)) {
                        found = record;
                        result = LZOK;
                    } else if (readStatus != LZOK) {
                        result = readStatus;
                    }
                }
            }
        } @catch (__unused NSException *e) { result = LZFailure; }
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    if (!result) {
        if (outRecord) *outRecord = found;
        if (outRev) *outRev = parsedRev;
        if (outObjects) *outObjects = parsedObjects;
    }
    return result;
}

static LZCKStatus LZFetchMetadata(LZCKCall *call, NSArray<CKRecordID *> *ids, NSString *scope,
                                  NSDictionary<CKRecordID *, NSString *> *expectedKeys,
                                  NSMutableDictionary<CKRecordID *, CKRecord *> **outRecords,
                                  NSMutableSet<CKRecordID *> **outMissing)
{
    if (!ids.count) {
        if (outRecords) *outRecords = [NSMutableDictionary dictionary];
        if (outMissing) *outMissing = [NSMutableSet set];
        return LZOK;
    }
    CKFetchRecordsOperation *op = [[CKFetchRecordsOperation alloc] initWithRecordIDs:ids];
    op.desiredKeys = @[LZScope, LZKey];
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    __block NSMutableDictionary<CKRecordID *, CKRecord *> *found = [NSMutableDictionary dictionaryWithCapacity:ids.count];
    __block NSMutableSet<CKRecordID *> *missing = [NSMutableSet set];
    op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
        @try {
            if (error && (![error.domain isEqual:CKErrorDomain] || error.code != CKErrorPartialFailure)) {
                result = LZErrorStatus(error, ids.count == 1 ? ids[0] : nil, ids.firstObject.zoneID);
            } else {
                NSDictionary *partial = error ? error.userInfo[CKPartialErrorsByItemIDKey] : nil;
                if (error && ![partial isKindOfClass:NSDictionary.class]) {
                    result = LZFailure;
                } else {
                    LZCKStatus loopStatus = LZOK;
                    for (CKRecordID *rid in ids) {
                        NSError *itemError = partial[rid];
                        if (itemError) {
                            LZCKStatus mapped = LZErrorStatus(itemError, rid, rid.zoneID);
                            if (mapped == LZMissing) {
                                [missing addObject:rid];
                                continue;
                            }
                            loopStatus = mapped == LZOK ? LZFailure : mapped;
                            break;
                        }
                        CKRecord *record = records[rid];
                        NSString *expectedKey = expectedKeys[rid];
                        if (!LZCheckRecord(record, rid, scope, expectedKey)) {
                            loopStatus = LZFailure;
                            break;
                        }
                        found[rid] = record;
                    }
                    result = loopStatus;
                }
            }
        } @catch (__unused NSException *e) { result = LZFailure; }
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status) return status;
    if (!result) {
        if (outRecords) *outRecords = found;
        if (outMissing) *outMissing = missing;
    }
    return result;
}

static LZCKStatus LZVerifyAbsent(LZCKCall *call, NSArray<CKRecordID *> *ids, NSString *scope,
                                 NSDictionary<CKRecordID *, NSString *> *expectedKeys)
{
    NSMutableDictionary<CKRecordID *, CKRecord *> *found = nil;
    NSMutableSet<CKRecordID *> *missing = nil;
    LZCKStatus status = LZFetchMetadata(call, ids, scope, expectedKeys, &found, &missing);
    if (status == LZNoZone) return LZOK;
    if (status != LZOK) return status;
    return found.count == 0 && missing.count == ids.count ? LZOK : LZFailure;
}

static LZCKStatus LZListWithRevision(LZCKCall *call, NSString *scope, NSString *prefix, CKRecordZoneID *zoneID, char **value)
{
    LZCKStatus status = LZVerifyAtomicZone(call, zoneID);
    if (status) return status;
    int64_t rev = 0;
    NSMutableDictionary<NSString *, NSDictionary *> *objects = nil;
    status = LZReadManifest(call, scope, zoneID, NULL, &rev, &objects);
    if (status == LZMissing) return LZNoZone;
    if (status) return status;
    NSData *json = LZBuildListedSnapshotJson(rev, objects, prefix);
    NSString *encoded = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : nil;
    status = [call check];
    if (status || !encoded) return status ?: LZFailure;
    *value = strdup(encoded.UTF8String);
    return *value ? LZOK : LZFailure;
}

static LZCKStatus LZList(LZCKCall *call, NSString *scope, NSString *prefix, CKRecordZoneID *zoneID, char **value)
{
    LZCKStatus status = LZVerifyAtomicZone(call, zoneID);
    if (status) return status;
    int64_t rev = 0;
    NSMutableDictionary<NSString *, NSDictionary *> *objects = nil;
    status = LZReadManifest(call, scope, zoneID, NULL, &rev, &objects);
    if (status == LZMissing) return LZNoZone;
    if (status) return status;
    NSData *json = LZBuildListedObjectsJson(objects, prefix);
    NSString *encoded = json ? [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] : nil;
    status = [call check];
    if (status || !encoded) return status ?: LZFailure;
    *value = strdup(encoded.UTF8String);
    return *value ? LZOK : LZFailure;
}

static LZCKStatus LZFetch(LZCKCall *call, CKRecordID *rid, NSString *scope, NSString *key, NSString *path, char **value)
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
        __block NSString *tag = nil;
        dispatch_semaphore_t done = dispatch_semaphore_create(0);
        __block LZCKStatus result = LZFailure;
        op.fetchRecordsCompletionBlock = ^(NSDictionary<CKRecordID *, CKRecord *> *records, NSError *error) {
            @try {
                CKRecord *record = records[rid];
                if (error) result = LZErrorStatus(error, rid, rid.zoneID);
                else if (LZCheckRecord(record, rid, scope, key)) {
                    tag = record.recordChangeTag;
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
        if ([key hasSuffix:@"/snapshot.bin"] && (!tag.length || !(*value = strdup(tag.UTF8String)))) return LZFailure;
        return LZOK;
    } @finally {
        if (stagingPath) unlink(stagingPath.fileSystemRepresentation);
    }
}

static LZCKStatus LZModifyAtomicBatch(LZCKCall *call, NSArray<CKRecord *> *saving,
                                      NSArray<CKRecordID *> *deleting, CKRecordZoneID *zoneID, char **savedTag)
{
    __block NSString *tag = nil;
    CKModifyRecordsOperation *op = [[CKModifyRecordsOperation alloc]
        initWithRecordsToSave:saving.count ? saving : nil
            recordIDsToDelete:deleting.count ? deleting : nil];
    op.savePolicy = CKRecordSaveIfServerRecordUnchanged;
    op.atomic = YES;
    dispatch_semaphore_t done = dispatch_semaphore_create(0);
    __block LZCKStatus result = LZFailure;
    NSSet<CKRecordID *> *expectedSaved = [NSSet setWithArray:[saving valueForKey:@"recordID"]];
    NSSet<CKRecordID *> *expectedDeleted = [NSSet setWithArray:deleting ?: @[]];
    op.modifyRecordsCompletionBlock = ^(NSArray<CKRecord *> *saved, NSArray<CKRecordID *> *removed, NSError *error) {
        if (error) {
            result = LZErrorStatus(error, nil, zoneID);
        } else {
            NSSet<CKRecordID *> *actualSaved = [NSSet setWithArray:[saved valueForKey:@"recordID"]];
            NSSet<CKRecordID *> *actualDeleted = [NSSet setWithArray:removed ?: @[]];
            if ([actualSaved isEqual:expectedSaved] && [actualDeleted isEqual:expectedDeleted]) {
                for (CKRecord *record in saved)
                    if ([record.recordID isEqual:saving.lastObject.recordID]) tag = record.recordChangeTag;
                result = LZOK;
            }
        }
        dispatch_semaphore_signal(done);
    };
    LZCKStatus status = [call run:op signal:done];
    if (status || result) return status ?: result;
    if (savedTag && (!tag.length || !(*savedTag = strdup(tag.UTF8String)))) return LZFailure;
    return LZOK;
}

static LZCKStatus LZPutAtomic(LZCKCall *call, CKRecordZoneID *zoneID, CKRecordID *rid,
                              NSString *scope, NSString *logical, NSString *path, NSDictionary *request, char **value)
{
    if (!request && [logical.lowercaseString hasSuffix:@"/snapshot.bin"]) return LZFailure;
    struct stat st;
    if (lstat(path.fileSystemRepresentation, &st) || !S_ISREG(st.st_mode)) return LZFailure;
    LZCKStatus zoneStatus = LZEnsureAtomicZone(call, zoneID);
    if (zoneStatus) return zoneStatus;

    CKRecordID *ctrlID = LZManifestID(zoneID);
    for (int attempt = 0; attempt < LZMaxAtomicConflictRetries; ++attempt) {
        LZCKStatus callStatus = [call check];
        if (callStatus) return callStatus;

        CKRecord *ctrlRecord = nil;
        int64_t rev = 0;
        NSMutableDictionary<NSString *, NSDictionary *> *objects = nil;
        LZCKStatus readStatus = LZReadManifest(call, scope, zoneID, &ctrlRecord, &rev, &objects);
        if (readStatus == LZMissing) {
            ctrlRecord = [[CKRecord alloc] initWithRecordType:LZType recordID:ctrlID];
            ctrlRecord[LZScope] = scope;
            ctrlRecord[LZKey] = LZManifestKey;
            rev = 0;
            objects = [NSMutableDictionary dictionary];
        } else if (readStatus != LZOK) {
            return readStatus;
        }

        // Every mutation advances this same atomic manifest. Check again on
        // every retry, including when cleanup won the first modify operation.
        // Never adopt the winning snapshot's tag for a stale payload.
        NSString *expectedTag = request[@"tag"];
        if (request && ((objects[logical] != nil) != (expectedTag.length > 0))) return LZConflict;
        if (request && !LZSnapshotReferencesPresent(request[@"groups"], objects)) return LZReferenceMissing;

        CKRecord *objRecord = nil;
        if (objects[logical] != nil || attempt > 0) {
            NSMutableDictionary<CKRecordID *, CKRecord *> *found = nil;
            NSMutableSet<CKRecordID *> *missing = nil;
            LZCKStatus metaStatus = LZFetchMetadata(call, @[rid], scope, @{rid: logical}, &found, &missing);
            if (request && metaStatus == LZMissing) return LZConflict;
            if (metaStatus != LZOK) return metaStatus;
            objRecord = found[rid];
        }
        if (request && (expectedTag.length ? ![expectedTag isEqual:objRecord.recordChangeTag] : objRecord != nil))
            return LZConflict;
        if (!objRecord) {
            objRecord = [[CKRecord alloc] initWithRecordType:LZType recordID:rid];
            objRecord[LZScope] = scope;
            objRecord[LZKey] = logical;
        }
        objRecord[LZAsset] = [[CKAsset alloc] initWithFileURL:[NSURL fileURLWithPath:path isDirectory:NO]];

        long long nowEpoch = (long long)floor(NSDate.date.timeIntervalSince1970);
        objects[logical] = @{@"r": rid.recordName, @"m": @(nowEpoch)};
        NSData *manifestBytes = LZSerializeManifestData(rev + 1, objects);
        if (!manifestBytes) return LZFailure;

        NSString *tempManifestPath = nil;
        LZCKStatus tempStatus = LZWriteTempAssetFile(manifestBytes, &tempManifestPath);
        if (tempStatus != LZOK) return tempStatus;

        LZCKStatus modifyStatus = LZFailure;
        @try {
            ctrlRecord[LZAsset] = [[CKAsset alloc] initWithFileURL:[NSURL fileURLWithPath:tempManifestPath isDirectory:NO]];
            modifyStatus = LZModifyAtomicBatch(call, @[ctrlRecord, objRecord], nil, zoneID, request ? value : NULL);
        } @finally {
            unlink(tempManifestPath.fileSystemRepresentation);
        }
        if (modifyStatus != LZConflict) return modifyStatus;
    }
    return LZThrottled;
}

static BOOL LZPrepareDeleteTargets(NSString *scope, CKRecordZoneID *zoneID, NSArray<NSString *> *keys,
                                   NSMutableArray<CKRecordID *> **outTargetIDs,
                                   NSMutableDictionary<CKRecordID *, NSString *> **outExpectedKeys)
{
    if (!keys.count || keys.count > LZMaxBatchDeleteCount) return NO;
    NSMutableArray<CKRecordID *> *targetIDs = [NSMutableArray arrayWithCapacity:keys.count];
    NSMutableDictionary<CKRecordID *, NSString *> *expectedKeys = [NSMutableDictionary dictionaryWithCapacity:keys.count];
    for (NSString *logical in keys) {
        if (!LZValidateLogicalKey(logical, NO)) return NO;
        NSString *recordName = LZExpectedRecordName(scope, logical);
        if (!recordName) return NO;
        CKRecordID *rid = [[CKRecordID alloc] initWithRecordName:recordName zoneID:zoneID];
        [targetIDs addObject:rid];
        expectedKeys[rid] = logical;
    }
    *outTargetIDs = targetIDs;
    *outExpectedKeys = expectedKeys;
    return YES;
}

static LZCKStatus LZExecuteAtomicDeleteAttempt(LZCKCall *call, CKRecordZoneID *zoneID, NSString *scope,
                                               NSArray<NSString *> *keys,
                                               NSArray<CKRecordID *> *targetIDs,
                                               NSDictionary<CKRecordID *, NSString *> *expectedKeys,
                                               BOOL requireExactRev, int64_t expectedRev,
                                               int64_t *outFinalRev)
{
    LZCKStatus callStatus = [call check];
    if (callStatus) return callStatus;

    CKRecord *ctrlRecord = nil;
    int64_t rev = 0;
    NSMutableDictionary<NSString *, NSDictionary *> *objects = nil;
    LZCKStatus readStatus = LZReadManifest(call, scope, zoneID, &ctrlRecord, &rev, &objects);
    if (readStatus == LZMissing) {
        if (requireExactRev && expectedRev != 0) return LZConflict;
        LZCKStatus absentStatus = LZVerifyAbsent(call, targetIDs, scope, expectedKeys);
        if (absentStatus == LZOK && outFinalRev) *outFinalRev = 0;
        return absentStatus;
    }
    if (readStatus != LZOK) return readStatus;
    if (requireExactRev && rev != expectedRev) return LZConflict;

    NSMutableDictionary<CKRecordID *, CKRecord *> *found = nil;
    NSMutableSet<CKRecordID *> *missing = nil;
    LZCKStatus metaStatus = LZFetchMetadata(call, targetIDs, scope, expectedKeys, &found, &missing);
    if (metaStatus != LZOK) return metaStatus;

    BOOL manifestChanged = NO;
    for (NSString *logical in keys) {
        if (objects[logical] != nil) {
            [objects removeObjectForKey:logical];
            manifestChanged = YES;
        }
    }
    NSArray<CKRecordID *> *presentIDs = [found allKeys];
    if (!manifestChanged && !presentIDs.count) {
        LZCKStatus absentStatus = LZVerifyAbsent(call, targetIDs, scope, expectedKeys);
        if (absentStatus == LZOK && outFinalRev) *outFinalRev = rev;
        return absentStatus;
    }

    int64_t nextRev = rev + 1;
    NSData *manifestBytes = LZSerializeManifestData(nextRev, objects);
    if (!manifestBytes) return LZFailure;

    NSString *tempManifestPath = nil;
    LZCKStatus tempStatus = LZWriteTempAssetFile(manifestBytes, &tempManifestPath);
    if (tempStatus != LZOK) return tempStatus;

    LZCKStatus modifyStatus = LZFailure;
    @try {
        ctrlRecord[LZAsset] = [[CKAsset alloc] initWithFileURL:[NSURL fileURLWithPath:tempManifestPath isDirectory:NO]];
        modifyStatus = LZModifyAtomicBatch(call, @[ctrlRecord], presentIDs, zoneID, NULL);
    } @finally {
        unlink(tempManifestPath.fileSystemRepresentation);
    }
    if (modifyStatus != LZOK) return modifyStatus;

    LZCKStatus absentStatus = LZVerifyAbsent(call, targetIDs, scope, expectedKeys);
    if (absentStatus == LZOK && outFinalRev) *outFinalRev = nextRev;
    return absentStatus;
}

static LZCKStatus LZSetRevOutput(int64_t rev, char **value)
{
    NSString *encoded = [NSString stringWithFormat:@"%lld", rev];
    *value = strdup(encoded.UTF8String);
    return *value ? LZOK : LZFailure;
}

static LZCKStatus LZDeleteAtomic(LZCKCall *call, CKRecordZoneID *zoneID, NSString *scope, NSArray<NSString *> *keys)
{
    NSMutableArray<CKRecordID *> *targetIDs = nil;
    NSMutableDictionary<CKRecordID *, NSString *> *expectedKeys = nil;
    if (!LZPrepareDeleteTargets(scope, zoneID, keys, &targetIDs, &expectedKeys)) return LZFailure;

    LZCKStatus zoneStatus = LZVerifyAtomicZone(call, zoneID);
    if (zoneStatus == LZNoZone) return LZOK;
    if (zoneStatus != LZOK) return zoneStatus;

    for (int attempt = 0; attempt < LZMaxAtomicConflictRetries; ++attempt) {
        LZCKStatus stepStatus = LZExecuteAtomicDeleteAttempt(
            call, zoneID, scope, keys, targetIDs, expectedKeys, NO, 0, NULL);
        if (stepStatus != LZConflict) return stepStatus;
    }
    return LZThrottled;
}

static LZCKStatus LZDeleteAtomicIfRevision(LZCKCall *call, CKRecordZoneID *zoneID, NSString *scope,
                                           int64_t expectedRev, NSArray<NSString *> *keys, char **value)
{
    if (expectedRev < 0 || !value) return LZFailure;
    NSMutableArray<CKRecordID *> *targetIDs = nil;
    NSMutableDictionary<CKRecordID *, NSString *> *expectedKeys = nil;
    if (!LZPrepareDeleteTargets(scope, zoneID, keys, &targetIDs, &expectedKeys)) return LZFailure;

    LZCKStatus zoneStatus = LZVerifyAtomicZone(call, zoneID);
    if (zoneStatus == LZNoZone) return LZSetRevOutput(0, value);
    if (zoneStatus != LZOK) return zoneStatus;

    int64_t finalRev = expectedRev;
    LZCKStatus stepStatus = LZExecuteAtomicDeleteAttempt(
        call, zoneID, scope, keys, targetIDs, expectedKeys, YES, expectedRev, &finalRev);
    if (stepStatus != LZOK) return stepStatus;
    return LZSetRevOutput(finalRev, value);
}

// Actions:
// 0 probe account, 1 list prefix from manifest, 2 exists, 3 download,
// 4 atomic upsert (object + manifest), 5 atomic delete single key,
// 6 probe zone & manifest, 7 ensure atomic zone exists, 8 atomic batch delete,
// 9 list prefix with manifest revision, 10 conditional batch delete if revision matches,
// 11 atomic snapshot publish with required object groups and read-time record change tag.
__attribute__((visibility("default")))
int lz_cloudkit_call(const char *container, const char *zone, int action, const char *recordName,
                     const char *key, const char *path, const char *expectedAccount,
                     double timeout, char **value)
{
    if (!value) return LZFailure;
    *value = NULL;
    if (!container || strcmp(container, LZ_ICLOUD_CONTAINER) ||
        action < 0 || action > 11 || !isfinite(timeout) || timeout <= 0) return LZFailure;
    @autoreleasepool { @try {
        if (@available(macOS 12.0, iOS 15.0, *)) {
            LZCKCall *call = [LZCKCall new];
            call.deadline = NSProcessInfo.processInfo.systemUptime + MIN(timeout, 86400.0);
            if (action != 0) {
                NSString *name = zone ? [NSString stringWithUTF8String:zone] : nil;
                call.expected = expectedAccount ? [NSString stringWithUTF8String:expectedAccount] : nil;
                if (!LZValidDigest(name, @"lz-sync-v2-") || !LZValidDigest(call.expected, @"")) return LZFailure;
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
                NSString *scope = [NSString stringWithUTF8String:zone];
                CKRecordZoneID *zoneID = [[CKRecordZoneID alloc] initWithZoneName:scope ownerName:CKCurrentUserDefaultName];
                if (action == 7) {
                    return LZEnsureAtomicZone(call, zoneID);
                }
                if (action == 6) {
                    LZCKStatus status = LZVerifyAtomicZone(call, zoneID);
                    if (status) return status;
                    status = LZReadManifest(call, scope, zoneID, NULL, NULL, NULL);
                    return status == LZMissing ? LZNoZone : status;
                }
                NSString *logical = key ? [NSString stringWithUTF8String:key] : nil;
                if (action == 1) {
                    if (!LZValidateLogicalKey(logical, YES)) return LZFailure;
                    return LZList(call, scope, logical, zoneID, value);
                }
                if (action == 9) {
                    if (!LZValidateLogicalKey(logical, YES)) return LZFailure;
                    return LZListWithRevision(call, scope, logical, zoneID, value);
                }
                if (action == 8) {
                    NSData *keyBytes = logical ? [logical dataUsingEncoding:NSUTF8StringEncoding] : nil;
                    NSArray<NSString *> *batch = keyBytes ? LZParseKeyListData(keyBytes) : nil;
                    if (!batch) return LZFailure;
                    return LZDeleteAtomic(call, zoneID, scope, batch);
                }
                if (action == 10) {
                    NSData *condBytes = logical ? [logical dataUsingEncoding:NSUTF8StringEncoding] : nil;
                    int64_t expectedRev = 0;
                    NSArray<NSString *> *batch = nil;
                    if (!condBytes || !LZParseConditionalDeleteData(condBytes, &expectedRev, &batch)) return LZFailure;
                    return LZDeleteAtomicIfRevision(call, zoneID, scope, expectedRev, batch, value);
                }
                NSDictionary *request = nil;
                if (action == 11) {
                    request = LZParseSnapshotPut(logical);
                    if (!request) return LZFailure;
                    logical = request[@"key"];
                }
                if (!LZValidateLogicalKey(logical, NO)) return LZFailure;
                NSString *name = recordName ? [NSString stringWithUTF8String:recordName] : nil;
                if (!LZMatches(scope, logical, name)) return LZFailure;
                CKRecordID *rid = [[CKRecordID alloc] initWithRecordName:name zoneID:zoneID];
                NSString *local = nil;
                if (action == 3 || action == 4 || action == 11) {
                    local = path ? [NSString stringWithUTF8String:path] : nil;
                    if (!local.isAbsolutePath) return LZFailure;
                }
                if (action == 2 || action == 3) return LZFetch(call, rid, scope, logical, local, value);
                if (action == 4 || action == 11) return LZPutAtomic(call, zoneID, rid, scope, logical, local, request, value);
                return LZDeleteAtomic(call, zoneID, scope, @[logical]);
            } @finally {
                [NSNotificationCenter.defaultCenter removeObserver:call];
            }
        }
        return LZFailure;
    } @catch (__unused NSException *exception) { return LZFailure; } }
}
