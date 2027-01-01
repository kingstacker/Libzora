#import <CommonCrypto/CommonDigest.h>
#import <Foundation/Foundation.h>
#include <math.h>

static const NSUInteger LZManifestMaxBytes = 4u * 1024u * 1024u;
static const NSUInteger LZMaxBatchDeleteCount = 32u;

static BOOL LZValidDigest(NSString *value, NSString *prefix)
{
    if (![value isKindOfClass:NSString.class] || value.length != prefix.length + 64) return NO;
    if (prefix.length && ![value hasPrefix:prefix]) return NO;
    NSCharacterSet *hex = [NSCharacterSet characterSetWithCharactersInString:@"0123456789abcdef"];
    return [[value substringFromIndex:prefix.length] rangeOfCharacterFromSet:hex.invertedSet].location == NSNotFound;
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

static NSString *LZExpectedRecordName(NSString *scope, NSString *key)
{
    if (!scope.length || !key.length) return nil;
    NSString *digest = LZDigest([NSString stringWithFormat:@"%@\n%@", scope, key]);
    return digest ? [@"obj-" stringByAppendingString:digest] : nil;
}

static BOOL LZMatches(NSString *scope, NSString *key, NSString *name)
{
    if (![name isKindOfClass:NSString.class] || !name.length) return NO;
    NSString *expected = LZExpectedRecordName(scope, key);
    return expected && [name isEqual:expected];
}

static BOOL LZValidateLogicalKey(NSString *key, BOOL isPrefix)
{
    if (![key isKindOfClass:NSString.class] || !key.length || key.length > 1024) return NO;
    if (![key hasPrefix:@"regions/"]) return NO;
    if ([key containsString:@"\\"] || [key containsString:@"//"]) return NO;
    if (!isPrefix && [key hasSuffix:@"/"]) return NO;
    for (NSUInteger i = 0; i < key.length; ++i) {
        unichar c = [key characterAtIndex:i];
        if (c < 0x20 || c == 0x7f) return NO;
    }
    NSString *trimmed = [key hasSuffix:@"/"] ? [key substringToIndex:key.length - 1] : key;
    for (NSString *part in [trimmed componentsSeparatedByString:@"/"]) {
        if ([part isEqual:@"."] || [part isEqual:@".."]) return NO;
    }
    return YES;
}

// The preconditions are local bridge input only. They are never added to the
// manifest or uploaded as record fields. An empty tag denotes create-only.
static inline NSDictionary *LZParseSnapshotPut(NSString *json)
{
    NSData *data = [json dataUsingEncoding:NSUTF8StringEncoding];
    if (!data.length || data.length > 65u * LZManifestMaxBytes) return nil;
    id request = [NSJSONSerialization JSONObjectWithData:data options:0 error:NULL];
    if (![request isKindOfClass:NSDictionary.class]) return nil;
    NSString *key = request[@"key"];
    NSString *tag = request[@"tag"];
    NSArray *groups = request[@"groups"];
    if (!LZValidateLogicalKey(key, NO) || ![key hasSuffix:@"/snapshot.bin"] ||
        ![tag isKindOfClass:NSString.class] || ![groups isKindOfClass:NSArray.class]) return nil;
    NSRange devices = [key rangeOfString:@"/devices/"];
    if (devices.location == NSNotFound) return nil;
    NSString *root = [[key substringToIndex:devices.location] stringByAppendingString:@"/objects/"];
    for (NSArray *group in groups) {
        if (![group isKindOfClass:NSArray.class] || !group.count) return nil;
        for (NSString *alias in group)
            if (!LZValidateLogicalKey(alias, NO) || ![alias hasPrefix:root] || [alias containsString:@"/objects/plain/"])
                return nil;
    }
    return request;
}

static inline BOOL LZSnapshotReferencesPresent(NSArray *groups, NSDictionary *objects)
{
    for (NSArray *group in groups) {
        BOOL present = NO;
        for (NSString *alias in group) {
            if (objects[alias]) { present = YES; break; }
        }
        if (!present) return NO;
    }
    return YES;
}

static BOOL LZParseManifestData(NSData *data, NSString *scope, int64_t *outRev,
                                NSMutableDictionary<NSString *, NSDictionary *> **outObjects)
{
    if (![data isKindOfClass:NSData.class] || !data.length || data.length > LZManifestMaxBytes) return NO;
    if (!LZValidDigest(scope, @"lz-sync-v2-")) return NO;
    id root = [NSJSONSerialization JSONObjectWithData:data options:0 error:NULL];
    if (![root isKindOfClass:NSDictionary.class]) return NO;
    NSNumber *version = root[@"v"];
    NSNumber *rev = root[@"rev"];
    NSDictionary *objects = root[@"objects"];
    if (![version isKindOfClass:NSNumber.class] || version.intValue != 2) return NO;
    if (![rev isKindOfClass:NSNumber.class] || rev.longLongValue < 0) return NO;
    if (![objects isKindOfClass:NSDictionary.class]) return NO;

    NSMutableDictionary<NSString *, NSDictionary *> *validated =
        [NSMutableDictionary dictionaryWithCapacity:objects.count];
    for (id rawKey in objects) {
        if (![rawKey isKindOfClass:NSString.class]) return NO;
        NSString *key = (NSString *)rawKey;
        if (!LZValidateLogicalKey(key, NO)) return NO;
        id rawEntry = objects[key];
        if (![rawEntry isKindOfClass:NSDictionary.class]) return NO;
        NSDictionary *entry = (NSDictionary *)rawEntry;
        id r = entry[@"r"];
        id m = entry[@"m"];
        if (![r isKindOfClass:NSString.class] || !LZMatches(scope, key, (NSString *)r)) return NO;
        if (![m isKindOfClass:NSNumber.class] || !isfinite(((NSNumber *)m).doubleValue)) return NO;
        validated[key] = @{@"r": r, @"m": @(((NSNumber *)m).longLongValue)};
    }
    if (outRev) *outRev = rev.longLongValue;
    if (outObjects) *outObjects = validated;
    return YES;
}

static NSData *LZSerializeManifestData(int64_t rev, NSDictionary<NSString *, NSDictionary *> *objects)
{
    if (rev < 0 || ![objects isKindOfClass:NSDictionary.class]) return nil;
    NSDictionary *payload = @{@"v": @2, @"rev": @(rev), @"objects": objects};
    NSData *data = [NSJSONSerialization dataWithJSONObject:payload options:0 error:NULL];
    if (!data || !data.length || data.length > LZManifestMaxBytes) return nil;
    return data;
}

static NSArray<NSDictionary *> *LZBuildListedItems(NSDictionary<NSString *, NSDictionary *> *objects, NSString *prefix)
{
    if (!LZValidateLogicalKey(prefix, YES)) return nil;
    NSMutableArray<NSString *> *keys = [NSMutableArray array];
    for (NSString *key in objects) {
        if ([key hasPrefix:prefix]) [keys addObject:key];
    }
    [keys sortUsingSelector:@selector(compare:)];
    NSMutableArray<NSDictionary *> *items = [NSMutableArray arrayWithCapacity:keys.count];
    for (NSString *key in keys) {
        NSDictionary *entry = objects[key];
        NSNumber *modified = entry[@"m"] ?: @0;
        [items addObject:@{@"k": key, @"m": modified}];
    }
    return items;
}

static NSData *LZBuildListedObjectsJson(NSDictionary<NSString *, NSDictionary *> *objects, NSString *prefix)
{
    NSArray<NSDictionary *> *items = LZBuildListedItems(objects, prefix);
    return items ? [NSJSONSerialization dataWithJSONObject:items options:0 error:NULL] : nil;
}

static NSData *LZBuildListedSnapshotJson(int64_t rev, NSDictionary<NSString *, NSDictionary *> *objects, NSString *prefix)
{
    if (rev < 0) return nil;
    NSArray<NSDictionary *> *items = LZBuildListedItems(objects, prefix);
    return items ? [NSJSONSerialization dataWithJSONObject:@{@"rev": @(rev), @"items": items} options:0 error:NULL] : nil;
}

static NSArray<NSString *> *LZValidateKeyArray(id parsed)
{
    if (![parsed isKindOfClass:NSArray.class]) return nil;
    NSArray *raw = (NSArray *)parsed;
    if (!raw.count || raw.count > LZMaxBatchDeleteCount) return nil;
    NSMutableOrderedSet<NSString *> *unique = [NSMutableOrderedSet orderedSetWithCapacity:raw.count];
    for (id item in raw) {
        if (![item isKindOfClass:NSString.class]) return nil;
        NSString *key = (NSString *)item;
        if (!LZValidateLogicalKey(key, NO)) return nil;
        if ([unique containsObject:key]) return nil;
        [unique addObject:key];
    }
    return [unique array];
}

static NSArray<NSString *> *LZParseKeyListData(NSData *data)
{
    if (![data isKindOfClass:NSData.class] || !data.length || data.length > 128u * 1024u) return nil;
    id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:NULL];
    return LZValidateKeyArray(parsed);
}

static BOOL LZParseConditionalDeleteData(NSData *data, int64_t *outRev, NSArray<NSString *> **outKeys)
{
    if (![data isKindOfClass:NSData.class] || !data.length || data.length > 128u * 1024u) return NO;
    id parsed = [NSJSONSerialization JSONObjectWithData:data options:0 error:NULL];
    if (![parsed isKindOfClass:NSDictionary.class]) return NO;
    NSDictionary *dict = (NSDictionary *)parsed;
    id rawRev = dict[@"rev"];
    if (![rawRev isKindOfClass:NSNumber.class] || CFGetTypeID((__bridge CFTypeRef)rawRev) == CFBooleanGetTypeID())
        return NO;
    NSNumber *revNum = (NSNumber *)rawRev;
    double revDouble = revNum.doubleValue;
    if (!isfinite(revDouble) || floor(revDouble) != revDouble || revNum.longLongValue < 0) return NO;
    NSArray<NSString *> *keys = LZValidateKeyArray(dict[@"keys"]);
    if (!keys) return NO;
    if (outRev) *outRev = revNum.longLongValue;
    if (outKeys) *outKeys = keys;
    return YES;
}
