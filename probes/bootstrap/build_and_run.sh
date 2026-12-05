#!/bin/bash
# Local build pipeline. Source .local-rimworld.env before invoking it.
# RW_IOS_SIMULATOR=1 selects an x86_64 simulator build for Unity 2022.3.
# RW_AUTOTEST=1 enables automated colony creation and the save/load check.
# Steps: plugins | stage | textures | worldtext | unity | xcode | install | data | launch | pull
set -euo pipefail
cd "$(dirname "$0")"
UDID=${UDID:-}
BID=${RW_BUNDLE_ID:-local.rimworld.mobile}
RW_WORK=${RW_WORK:-$HOME/work/scratch/rimworld-ios}
BOOT_TMP=${BOOT_TMP:-$RW_WORK/rw-bootstrap}
GAME_APP=${GAME_APP:-$PWD/../../RimWorldMac-nosteam.app}
UNITY=${UNITY:-/Applications/Unity/Hub/Editor/2022.3.35f1/Unity.app/Contents/MacOS/Unity}
export GAME_APP RW_WORK
export RW_IOS_SIMULATOR=${RW_IOS_SIMULATOR:-0}
if [ "$RW_IOS_SIMULATOR" = 1 ]; then
  export RW_BUILD_PATH=${RW_BUILD_PATH:-build/ios-simulator}
  RW_DERIVED_DATA=${RW_DERIVED_DATA:-$RW_WORK/xcode-simulator}
  PRODUCT_DIR=Release-iphonesimulator
  UDID=${UDID:-${RW_IPAD_SIMULATOR:-}}
else
  export RW_BUILD_PATH=${RW_BUILD_PATH:-build/ios}
  RW_DERIVED_DATA=${RW_DERIVED_DATA:-$RW_WORK/xcode-device}
  PRODUCT_DIR=Release-iphoneos
fi
APP=${RW_APP_PATH:-$RW_DERIVED_DATA/Build/Products/$PRODUCT_DIR/RimWorldMobile.app}
mkdir -p "$BOOT_TMP"
require_device() { [ -n "$UDID" ] || { echo 'Set UDID to the paired iPhone or iPad identifier.' >&2; exit 2; }; }
for step in "$@"; do case $step in
  plugins) python3 ../../tools/pipeline/stage_plugins.py ;;
  stage)   python3 ../../tools/pipeline/stage_game_data.py ;;
  textures) python3 ../../tools/pipeline/stage_texture_resources.py
           python3 ../../tools/pipeline/texture_import_spec.py ;;
  worldtext) python3 ../../tools/pipeline/stage_world_text.py
           export RW_WORLD_TEXT_MANIFEST="$RW_WORK/world-text-import.json"
           "$UNITY" -batchmode -nographics -quit -projectPath "$PWD" -buildTarget iOS -executeMethod OwnedWorldTextImporter.Run -logFile "$BOOT_TMP/world-text-import.log" ;;
  unity)   "$UNITY" -batchmode -nographics -quit -projectPath "$PWD" -buildTarget iOS -executeMethod BootstrapBuilder.BuildIOS -logFile "$BOOT_TMP/unity-build.log"
           ./repatch_ios.sh ;;
  xcode)   if [ "$RW_IOS_SIMULATOR" = 1 ]; then
             xcodebuild -project "$RW_BUILD_PATH/Unity-iPhone.xcodeproj" -scheme Unity-iPhone -configuration Release \
               -destination 'generic/platform=iOS Simulator' -derivedDataPath "$RW_DERIVED_DATA" -jobs 6 \
               ARCHS=x86_64 EXCLUDED_ARCHS=arm64 CODE_SIGNING_ALLOWED=NO COMPILER_INDEX_STORE_ENABLE=NO build > "$BOOT_TMP/xcode-simulator.log" 2>&1
           elif [ -n "$UDID" ]; then
             device_options=(-project "$RW_BUILD_PATH/Unity-iPhone.xcodeproj" -scheme Unity-iPhone -configuration Release
               -destination "id=$UDID" -derivedDataPath "$RW_DERIVED_DATA" -jobs 6
               -allowProvisioningUpdates -allowProvisioningDeviceRegistration)
             if [ -n "${RW_TEAM_ID:-}" ]; then device_options+=("DEVELOPMENT_TEAM=$RW_TEAM_ID"); fi
             xcodebuild "${device_options[@]}" build > "$BOOT_TMP/xcode-build.log" 2>&1
           else
             xcodebuild -project "$RW_BUILD_PATH/Unity-iPhone.xcodeproj" -scheme Unity-iPhone -configuration Release \
               -destination 'generic/platform=iOS' -derivedDataPath "$RW_DERIVED_DATA" -jobs 6 CODE_SIGNING_ALLOWED=NO COMPILER_INDEX_STORE_ENABLE=NO build > "$BOOT_TMP/xcode-build.log" 2>&1
           fi ;;
  install) require_device
           if [ "$RW_IOS_SIMULATOR" = 1 ]; then xcrun simctl install "$UDID" "$APP"
           else xcrun devicectl device install app --device "$UDID" "$APP"; fi ;;
  data)    echo 'Game data is bundled in the app and installed automatically on first launch.' ;;
  launch)  require_device
           if [ "$RW_IOS_SIMULATOR" = 1 ]; then xcrun simctl launch --terminate-running-process --arch=x86_64 "$UDID" "$BID"
           else xcrun devicectl device process launch --device "$UDID" --terminate-existing "$BID"; fi ;;
  pull)    require_device
           if [ "$RW_IOS_SIMULATOR" = 1 ]; then
             CONTAINER=$(xcrun simctl get_app_container "$UDID" "$BID" data)
             cp "$CONTAINER/Documents/bootstrap.log" "$BOOT_TMP/bootstrap.log"
           else xcrun devicectl device copy from --device "$UDID" --domain-type appDataContainer --domain-identifier "$BID" \
             --source Documents/bootstrap.log --destination "$BOOT_TMP/bootstrap.log"; fi ;;
  *)       echo "Unknown step: $step" >&2; exit 2 ;;
esac; done
