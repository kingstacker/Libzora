#!/bin/bash
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
output="$(mktemp -d "${TMPDIR:-/tmp}/libzora-ios-logic.XXXXXX")"
trap 'rm -rf "$output"' EXIT

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeLibraryModels.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeBridge.Sync.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeSyncRunTests.swift" \
  -o "$output/native-sync-run-tests"
"$output/native-sync-run-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeCaptchaNavigationPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeCaptchaNavigationTests.swift" \
  -o "$output/native-captcha-navigation-tests"
"$output/native-captcha-navigation-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeTabBarVisibilityPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeTabBarVisibilityLogicTests.swift" \
  -o "$output/native-tab-bar-visibility-tests"
"$output/native-tab-bar-visibility-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeLibraryModels.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeBookSeries.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeSeriesPresentationPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeLibraryBatchPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeLibraryScrollChromePolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeSyncKeyConfirmation.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAdaptiveLayout.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeLibraryLogicTests.swift" \
  -o "$output/native-library-tests"
"$output/native-library-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeLibraryModels.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAmbientSampling.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeAmbientLogicTests.swift" \
  -o "$output/native-ambient-tests"
"$output/native-ambient-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativePreferenceEdits.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderSearchCursor.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeBookOpenTransitionPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeSwipeDeletePolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeBookReflectionPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeSelectionToolbarLayout.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeStateLogicTests.swift" \
  -o "$output/native-state-tests"
"$output/native-state-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderOpenPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeReaderOpenLogicTests.swift" \
  -o "$output/native-reader-open-tests"
"$output/native-reader-open-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderFontPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeReaderFontLogicTests.swift" \
  -o "$output/native-reader-font-tests"
"$output/native-reader-font-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderSpeechDockPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeReaderSpeechDockLogicTests.swift" \
  -o "$output/native-reader-speech-dock-tests"
"$output/native-reader-speech-dock-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderSpeechCacheProgress.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeSpeechCacheProgressTests.swift" \
  -o "$output/native-speech-cache-progress-tests"
"$output/native-speech-cache-progress-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReaderPresentationPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeWidgetNavigationPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeBookOpenTransitionPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeReaderPresentationLogicTests.swift" \
  -o "$output/native-reader-presentation-tests"
"$output/native-reader-presentation-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Widgets/Shared/CompanionBotanicalArtwork.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetModels.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetContinueBooksLayout.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeAppearance.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeModel.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeGeometry.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeBotanicalGeometry.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeSolarTerms.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreePhenology.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeFestivalLayout.swift" \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeSolarTermScene.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/WidgetReadingTreeLogicTests.swift" \
  -o "$output/widget-tree-tests"
"$output/widget-tree-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Widgets/Shared/WidgetReadingTreeSolarTerms.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/WidgetSolarTermLogicTests.swift" \
  -o "$output/widget-solar-term-tests"
"$output/widget-solar-term-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeMarkdownParser.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeMarkdownLogicTests.swift" \
  -o "$output/native-markdown-tests"
"$output/native-markdown-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeDataSafetyPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeDataSafetyLogicTests.swift" \
  -o "$output/native-data-safety-tests"
"$output/native-data-safety-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeRegistrationPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeRegistrationLogicTests.swift" \
  -o "$output/native-registration-tests"
"$output/native-registration-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAccountSecurityPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeAccountSecurityLogicTests.swift" \
  -o "$output/native-account-security-tests"
"$output/native-account-security-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAccountSecurityPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeStoreKitPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeStoreKitLogicTests.swift" \
  -o "$output/native-storekit-tests"
"$output/native-storekit-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAccountSecurityPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeMembershipReadPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeOfficialCloudStorage.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeMembershipReadPolicyTests.swift" \
  -o "$output/native-membership-read-tests"
"$output/native-membership-read-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAccountSecurityPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeStoreKitPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeCloudStoreKitPolicy.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeCloudStoreKitLogicTests.swift" \
  -o "$output/native-cloud-storekit-tests"
"$output/native-cloud-storekit-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeAccountSecurityPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeMembershipReadPolicy.swift" \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeOfficialCloudStorage.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeOfficialCloudStorageTests.swift" \
  -o "$output/native-official-cloud-storage-tests"
"$output/native-official-cloud-storage-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativePageTabLayout.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativePageTabLayoutTests.swift" \
  -o "$output/native-page-tab-layout-tests"
"$output/native-page-tab-layout-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/ReaderImageDismissGesture.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/ReaderImageDismissGestureTests.swift" \
  -o "$output/reader-image-dismiss-gesture-tests"
"$output/reader-image-dismiss-gesture-tests"

xcrun --sdk macosx swiftc -swift-version 5 -parse-as-library \
  "$root/src/Libzora.Mobile.iOS/NativeUI/NativeReadingReportModel.swift" \
  "$root/tests/Libzora.Mobile.iOS.LogicTests/NativeReadingReportModelTests.swift" \
  -o "$output/native-reading-report-model-tests"
"$output/native-reading-report-model-tests"
