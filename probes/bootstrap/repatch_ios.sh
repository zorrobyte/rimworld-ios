#!/bin/bash
# Re-applies M1 post-Unity-export patches to build/ios (idempotent-guarded).
# Unity REGENERATES build/ios on every BuildIOS run, wiping:
#   1. Classes/UnityAppController.mm: UnitySceneDelegate + diagnostic
#   2. Info.plist UIApplicationSceneManifest -> UnitySceneDelegate
#   3. Edge gesture deferral in Classes/UI/UnityViewControllerBase.mm
# Usage: ./repatch_ios.sh  (run from probes/ios-control/)
# Build + install (see reports/ios-control.md section 6):
#   xcodebuild -project build/ios/Unity-iPhone.xcodeproj -scheme Unity-iPhone \
#     -configuration Release -destination "id=<UDID>" \
#     -derivedDataPath build/DerivedData -allowProvisioningUpdates build
#   (destination MUST be the device id so Xcode adds the UDID to the new
#    bundle id's profile; a generic/platform=iOS build yields a profile that
#    fails install with 0xe8008012.)
set -e
cd "$(dirname "$0")"
export RW_BUILD_PATH="${RW_BUILD_PATH:-build/ios}"

python3 - <<'PYEOF'
import os
controller = os.path.join(os.environ['RW_BUILD_PATH'], "Classes/UI/UnityViewControllerBase.mm")
with open(controller) as f:
    view = f.read()
if "preferredScreenEdgesDeferringSystemGestures" not in view:
    implementation = "@implementation UnityViewControllerBase"
    assert view.count(implementation) == 1, "UnityViewControllerBase implementation not found"
    view = view.replace(implementation, implementation + '''

- (UIRectEdge)preferredScreenEdgesDeferringSystemGestures
{
    return UIRectEdgeBottom;
}
''', 1)
    with open(controller, "w") as f:
        f.write(view)
    print("Bottom screen edge gesture deferral applied")

p = os.path.join(os.environ['RW_BUILD_PATH'], "Classes/UnityAppController.mm")
s = open(p).read()
if "@interface UnitySceneDelegate" in s:
    print("UnitySceneDelegate already installed")
    raise SystemExit(0)

# (a) Diagnostic after showGameUI: logs window + scene attachment state.
old = """    [self showGameUI];
    [self createDisplayLink];"""
new = """    [self showGameUI];
    ::printf("-> startUnity: showGameUI done, window=%p scene=%p\\n",
        _window, _window ? _window.windowScene : nil);
    [self createDisplayLink];"""
assert old in s, "startUnity anchor not found"
s = s.replace(old, new, 1)

# (b) Standalone scene delegate (UIKit instantiates it from the Info.plist
#     manifest). The app delegate (UnityAppController) is NOT a scene delegate:
#     UIKit only calls scene methods on classes conforming to
#     UIWindowSceneDelegate, and with scenes enabled UIKit no longer sends the
#     UIApplicationDelegate active/background callbacks, so we forward them.
#     Unity creates its window at didFinishLaunching when connectedScenes is
#     still empty (window.windowScene == nil); attach it in willConnect.
s += '''

// ---- UIScene shim (bootstrap probe) ----
@interface UnityAppController (SceneShim)
- (void)applicationDidBecomeActive:(UIApplication*)application;
- (void)applicationWillResignActive:(UIApplication*)application;
- (void)applicationDidEnterBackground:(UIApplication*)application;
- (void)applicationWillEnterForeground:(UIApplication*)application;
@end

API_AVAILABLE(ios(13.0))
@interface UnitySceneDelegate : UIResponder<UIWindowSceneDelegate>
@property (strong, nonatomic) UIWindow* window;
@end

@implementation UnitySceneDelegate
- (void)scene:(UIScene*)scene willConnectToSession:(UISceneSession*)session options:(UISceneConnectionOptions*)connectionOptions
{
    ::printf("-> UnitySceneDelegate willConnect scene=%p\\n", scene);
    if (![scene isKindOfClass: [UIWindowScene class]])
        return;
    UIWindow* w = GetAppController().window;
    if (w != nil && w.windowScene == nil)
        w.windowScene = (UIWindowScene*)scene;
    [w makeKeyAndVisible];
    ::printf("-> UnitySceneDelegate window=%p windowScene=%p key=%d hidden=%d frame=%s\\n", w, w.windowScene, (int)w.isKeyWindow, (int)w.hidden, NSStringFromCGRect(w.frame).UTF8String);
}
// Opt out of scene state restoration (SwiftUI-default delegate crashed here).
- (NSUserActivity*)stateRestorationActivityForScene:(UIScene*)scene { return nil; }
- (void)sceneDidBecomeActive:(UIScene*)scene
{
    ::printf("-> UnitySceneDelegate sceneDidBecomeActive\\n");
    [GetAppController() applicationDidBecomeActive: [UIApplication sharedApplication]];
}
- (void)sceneWillResignActive:(UIScene*)scene
{
    ::printf("-> UnitySceneDelegate sceneWillResignActive\\n");
    [GetAppController() applicationWillResignActive: [UIApplication sharedApplication]];
}
- (void)sceneDidEnterBackground:(UIScene*)scene
{
    ::printf("-> UnitySceneDelegate sceneDidEnterBackground\\n");
    [GetAppController() applicationDidEnterBackground: [UIApplication sharedApplication]];
}
- (void)sceneWillEnterForeground:(UIScene*)scene
{
    ::printf("-> UnitySceneDelegate sceneWillEnterForeground\\n");
    [GetAppController() applicationWillEnterForeground: [UIApplication sharedApplication]];
}
@end
'''
open(p, "w").write(s)
print("UnityAppController.mm shim applied")
PYEOF

python3 - <<'PYEOF'
import plistlib, os
p = os.path.join(os.environ['RW_BUILD_PATH'], "Info.plist")
d = plistlib.load(open(p, "rb"))
d["UIApplicationSceneManifest"] = {
    "UIApplicationSupportsMultipleScenes": False,
    "UISceneConfigurations": {
        "UIWindowSceneSessionRoleApplication": [
            {
                "UISceneConfigurationName": "UnitySceneConfiguration",
                "UISceneDelegateClassName": "UnitySceneDelegate",
            }
        ]
    },
}
# iPad trackpad/mouse: deliver pointer clicks as UITouchTypeIndirectPointer (not fake
# finger touches) and enable scroll/pinch recognizers (Plugins/iOS/RWGestures.mm).
d["UIApplicationSupportsIndirectInputEvents"] = True
d["CADisableMinimumFrameDurationOnPhone"] = True
plistlib.dump(d, open(p, "wb"))
print("Info.plist scene manifest + indirect input applied")
PYEOF

# Signing and the bundle identifier are set by BootstrapBuilder from the
# caller's environment. Never replace them with another user's team.
plutil -lint "$RW_BUILD_PATH/Info.plist"
