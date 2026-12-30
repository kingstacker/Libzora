#import "../../../src/Libzora.Platform.Common/Apple/LibzoraCloudKitManifest.h"
#import <Foundation/Foundation.h>
#include <assert.h>
#include <stdio.h>

int main(void)
{
    @autoreleasepool {
        NSString *digest = LZDigest(@"unit-test-scope");
        assert(digest.length == 64);
        NSString *v2Scope = [@"lz-sync-v2-" stringByAppendingString:digest];
        NSString *v1Scope = [@"lz-sync-v1-" stringByAppendingString:digest];
        assert(LZValidDigest(v2Scope, @"lz-sync-v2-"));
        assert(!LZValidDigest(v1Scope, @"lz-sync-v2-"));
        assert(!LZValidDigest(@"lz-sync-v2-XYZ", @"lz-sync-v2-"));

        assert(LZValidateLogicalKey(@"regions/international/libzora/devices/", YES));
        assert(!LZValidateLogicalKey(@"regions/international/libzora/devices/", NO));
        assert(LZValidateLogicalKey(@"regions/international/libzora/objects/enc/abc", NO));
        assert(!LZValidateLogicalKey(@"regions/international/libzora/../secret", NO));
        assert(!LZValidateLogicalKey(@"regions/international/libzora//bad", NO));
        assert(!LZValidateLogicalKey(@"other/root/file", NO));

        NSString *k1 = @"regions/international/libzora/devices/dev1/snapshot.bin";
        NSString *k2 = @"regions/international/libzora/objects/enc/blob1";
        NSDictionary *objects = @{
            k2: @{@"r": LZExpectedRecordName(v2Scope, k2), @"m": @1734400002LL},
            k1: @{@"r": LZExpectedRecordName(v2Scope, k1), @"m": @1734400001LL}
        };
        NSData *serialized = LZSerializeManifestData(7, objects);
        assert(serialized != nil);

        int64_t rev = 0;
        NSMutableDictionary<NSString *, NSDictionary *> *parsed = nil;
        assert(LZParseManifestData(serialized, v2Scope, &rev, &parsed));
        assert(rev == 7);
        assert(parsed.count == 2);
        assert([parsed[k1][@"m"] longLongValue] == 1734400001LL);

        // Reject wrong scope / V1 scope / tampered record mapping.
        assert(!LZParseManifestData(serialized, v1Scope, &rev, &parsed));
        NSString *otherScope = [@"lz-sync-v2-" stringByAppendingString:LZDigest(@"other-scope")];
        assert(!LZParseManifestData(serialized, otherScope, &rev, &parsed));

        NSData *tampered = [NSJSONSerialization dataWithJSONObject:@{
            @"v": @2,
            @"rev": @1,
            @"objects": @{k1: @{@"r": @"obj-0000000000000000000000000000000000000000000000000000000000000000", @"m": @1}}
        } options:0 error:NULL];
        assert(!LZParseManifestData(tampered, v2Scope, &rev, &parsed));

        NSData *listedJson = LZBuildListedObjectsJson(parsed, @"regions/international/libzora/objects/");
        assert(listedJson != nil);
        NSArray *listed = [NSJSONSerialization JSONObjectWithData:listedJson options:0 error:NULL];
        assert([listed isKindOfClass:NSArray.class] && listed.count == 1);
        assert([listed[0][@"k"] isEqual:k2]);
        assert([listed[0][@"m"] longLongValue] == 1734400002LL);

        NSData *batchData = [NSJSONSerialization dataWithJSONObject:@[k1, k2] options:0 error:NULL];
        NSArray<NSString *> *batch = LZParseKeyListData(batchData);
        assert(batch.count == 2);
        NSData *dupBatch = [NSJSONSerialization dataWithJSONObject:@[k1, k1] options:0 error:NULL];
        assert(LZParseKeyListData(dupBatch) == nil);
        NSData *emptyBatch = [NSJSONSerialization dataWithJSONObject:@[] options:0 error:NULL];
        assert(LZParseKeyListData(emptyBatch) == nil);

        NSData *snapshotJson = LZBuildListedSnapshotJson(7, parsed, @"regions/international/libzora/objects/");
        assert(snapshotJson != nil);
        NSDictionary *snapshotDict = [NSJSONSerialization JSONObjectWithData:snapshotJson options:0 error:NULL];
        assert([snapshotDict isKindOfClass:NSDictionary.class]);
        assert([snapshotDict[@"rev"] longLongValue] == 7);
        NSArray *snapshotItems = snapshotDict[@"items"];
        assert([snapshotItems isKindOfClass:NSArray.class] && snapshotItems.count == 1);
        assert([snapshotItems[0][@"k"] isEqual:k2]);

        int64_t condRev = -1;
        NSArray<NSString *> *condKeys = nil;
        NSData *condData = [NSJSONSerialization dataWithJSONObject:@{@"rev": @7, @"keys": @[k1, k2]} options:0 error:NULL];
        assert(LZParseConditionalDeleteData(condData, &condRev, &condKeys));
        assert(condRev == 7 && condKeys.count == 2);

        NSData *negRev = [NSJSONSerialization dataWithJSONObject:@{@"rev": @(-1), @"keys": @[k1]} options:0 error:NULL];
        assert(!LZParseConditionalDeleteData(negRev, &condRev, &condKeys));
        NSData *boolRev = [NSJSONSerialization dataWithJSONObject:@{@"rev": @YES, @"keys": @[k1]} options:0 error:NULL];
        assert(!LZParseConditionalDeleteData(boolRev, &condRev, &condKeys));
        NSData *floatRev = [NSJSONSerialization dataWithJSONObject:@{@"rev": @(7.5), @"keys": @[k1]} options:0 error:NULL];
        assert(!LZParseConditionalDeleteData(floatRev, &condRev, &condKeys));
        NSData *badCondKeys = [NSJSONSerialization dataWithJSONObject:@{@"rev": @7, @"keys": @[]} options:0 error:NULL];
        assert(!LZParseConditionalDeleteData(badCondKeys, &condRev, &condKeys));

        NSMutableArray *tooMany = [NSMutableArray arrayWithCapacity:33];
        for (int i = 0; i < 33; ++i)
            [tooMany addObject:[NSString stringWithFormat:@"regions/international/libzora/objects/enc/k-%d", i]];
        NSData *tooManyData = [NSJSONSerialization dataWithJSONObject:@{@"rev": @7, @"keys": tooMany} options:0 error:NULL];
        assert(!LZParseConditionalDeleteData(tooManyData, &condRev, &condKeys));

        NSDictionary *(^parsePut)(NSArray *, id) = ^NSDictionary *(NSArray *groups, id tag) {
            NSData *json = [NSJSONSerialization dataWithJSONObject:@{ @"key": k1, @"tag": tag, @"groups": groups }
                                                            options:0 error:NULL];
            return LZParseSnapshotPut([[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding]);
        };
        NSString *alternate = @"regions/international/libzora/objects/encrypted/other/body";
        NSString *legacy = @"regions/international/libzora/objects/encrypted/v2/legacy";
        NSDictionary *put = parsePut(@[@[alternate, k2], @[legacy]], @"read-tag");
        assert([put[@"tag"] isEqual:@"read-tag"]);
        assert(!LZSnapshotReferencesPresent(put[@"groups"], parsed)); // missing second body
        NSMutableDictionary *fresh = [parsed mutableCopy];
        fresh[legacy] = @{};
        assert(LZSnapshotReferencesPresent(put[@"groups"], fresh)); // second alias is sufficient
        [fresh removeObjectForKey:k2]; // cleanup won the manifest CAS
        assert(!LZSnapshotReferencesPresent(put[@"groups"], fresh));
        fresh[alternate] = @{};
        assert(LZSnapshotReferencesPresent(put[@"groups"], fresh));
        assert(parsePut(@[], @"")); // empty library, create-only
        assert(!parsePut(@[@[]], @"tag"));
        assert(!parsePut(@[@[k1]], @"tag"));
        assert(!parsePut(@[@[@"regions/china/libzora/objects/encrypted/a"]], @"tag"));
        assert(!parsePut(@[@[@"regions/international/libzora/objects/plain/a"]], @"tag"));
        assert(!parsePut(@[@[k2]], NSNull.null));

        printf("CloudKitV2ManifestTests passed\n");
    }
    return 0;
}
