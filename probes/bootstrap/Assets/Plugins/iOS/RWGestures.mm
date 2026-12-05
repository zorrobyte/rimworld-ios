// Trackpad/mouse gestures Unity's legacy input doesn't surface on iPadOS:
// two-finger scroll and trackpad pinch. Accumulated here, drained by TouchInput.cs.
// Also: real-time hardware-keyboard state for camera keys (GCKeyboard), since Unity only
// sees iOS key presses through text input (initial delay, then repeat).
// Needs Info.plist UIApplicationSupportsIndirectInputEvents=YES (repatch_ios.sh).
#import <UIKit/UIKit.h>
#import <GameController/GameController.h>

extern UIViewController* UnityGetGLViewController();

// Normalized bottom-up coordinates, matching Unity's Screen.safeArea convention.
// Read the active view on every call; neither the main screen nor device model
// describes the current display when iPhone Duo changes pose.
extern "C" bool RWViewport_GetSafeArea(float* x, float* y, float* width, float* height, float* density)
{
    UIView* view = UnityGetGLViewController().view;
    *density = view != nil && view.contentScaleFactor > 0 ? view.contentScaleFactor : 1.f;
    if (view == nil || view.window == nil) return false;
    CGRect bounds = view.bounds;
    if (bounds.size.width <= 0 || bounds.size.height <= 0) return false;
    UIEdgeInsets inset = view.safeAreaInsets;
    *x = inset.left / bounds.size.width;
    *y = inset.bottom / bounds.size.height;
    *width = (bounds.size.width - inset.left - inset.right) / bounds.size.width;
    *height = (bounds.size.height - inset.top - inset.bottom) / bounds.size.height;
    return *width > 0 && *height > 0;
}

extern "C" bool RWDevice_ThermalLimited()
{
    return NSProcessInfo.processInfo.thermalState >= NSProcessInfoThermalStateSerious;
}

static float gScrollY = 0.f;
static float gPinch = 1.f;

@interface RWGestureHandler : NSObject <UIGestureRecognizerDelegate>
@end

@implementation RWGestureHandler
- (void)onScroll:(UIPanGestureRecognizer*)g
{
    CGPoint t = [g translationInView:g.view];
    gScrollY += t.y;
    [g setTranslation:CGPointZero inView:g.view];
}
- (void)onPinch:(UIPinchGestureRecognizer*)g
{
    if (g.scale > 0.f) gPinch *= g.scale;
    g.scale = 1.f;
}
- (BOOL)gestureRecognizer:(UIGestureRecognizer*)a shouldRecognizeSimultaneouslyWithGestureRecognizer:(UIGestureRecognizer*)b
{
    return YES;
}
@end

static RWGestureHandler* gHandler = nil;
static __weak UIView* gGestureView;
static UIPanGestureRecognizer* gScrollRecognizer;
static UIPinchGestureRecognizer* gPinchRecognizer;

extern "C" bool RWGestures_Install()
{
    UIView* view = UnityGetGLViewController().view;
    if (view == nil) return false;
    if (view == gGestureView) return true;
    [gGestureView removeGestureRecognizer:gScrollRecognizer];
    [gGestureView removeGestureRecognizer:gPinchRecognizer];
    gGestureView = view;
    gScrollY = 0.f;
    gPinch = 1.f;
    if (gHandler == nil) gHandler = [RWGestureHandler new];

    // Scroll only (no touches): trackpad two-finger scroll and mouse wheel.
    UIPanGestureRecognizer* scroll = [[UIPanGestureRecognizer alloc] initWithTarget:gHandler action:@selector(onScroll:)];
    scroll.allowedScrollTypesMask = UIScrollTypeMaskAll;
    scroll.maximumNumberOfTouches = 0;
    scroll.cancelsTouchesInView = NO;
    scroll.delegate = gHandler;
    [view addGestureRecognizer:scroll];
    gScrollRecognizer = scroll;

    // Trackpad pinch only; finger pinch stays with TouchInput.cs.
    UIPinchGestureRecognizer* pinch = [[UIPinchGestureRecognizer alloc] initWithTarget:gHandler action:@selector(onPinch:)];
    pinch.allowedTouchTypes = @[ @(UITouchTypeIndirectPointer) ];
    pinch.cancelsTouchesInView = NO;
    pinch.delegate = gHandler;
    [view addGestureRecognizer:pinch];
    gPinchRecognizer = pinch;
    return true;
}

extern "C" float RWGestures_TakeScrollY()
{
    float v = gScrollY;
    gScrollY = 0.f;
    return v;
}

extern "C" float RWGestures_TakePinch()
{
    float v = gPinch;
    gPinch = 1.f;
    return v;
}

// Bitmask of held camera keys: W=1 A=2 S=4 D=8 Up=16 Left=32 Down=64 Right=128; -1 = no keyboard.
extern "C" int RWKeys_CameraMask()
{
    if (@available(iOS 14.0, *))
    {
        GCKeyboardInput* k = GCKeyboard.coalescedKeyboard.keyboardInput;
        if (k == nil) return -1;
        int m = 0;
        if ([k buttonForKeyCode:GCKeyCodeKeyW].pressed) m |= 1;
        if ([k buttonForKeyCode:GCKeyCodeKeyA].pressed) m |= 2;
        if ([k buttonForKeyCode:GCKeyCodeKeyS].pressed) m |= 4;
        if ([k buttonForKeyCode:GCKeyCodeKeyD].pressed) m |= 8;
        if ([k buttonForKeyCode:GCKeyCodeUpArrow].pressed) m |= 16;
        if ([k buttonForKeyCode:GCKeyCodeLeftArrow].pressed) m |= 32;
        if ([k buttonForKeyCode:GCKeyCodeDownArrow].pressed) m |= 64;
        if ([k buttonForKeyCode:GCKeyCodeRightArrow].pressed) m |= 128;
        return m;
    }
    return -1;
}

// Called on Unity's player thread, where the UIKit gesture recognizers run.
extern "C" void RWHaptics_Impact(int style)
{
    static UIImpactFeedbackGenerator* light;
    static UIImpactFeedbackGenerator* medium;
    static UISelectionFeedbackGenerator* selection;
    switch (style)
    {
        case 0:
            if (light == nil) light = [[UIImpactFeedbackGenerator alloc] initWithStyle:UIImpactFeedbackStyleLight];
            [light impactOccurred];
            break;
        case 1:
            if (medium == nil) medium = [[UIImpactFeedbackGenerator alloc] initWithStyle:UIImpactFeedbackStyleMedium];
            [medium impactOccurred];
            break;
        case 2:
            if (selection == nil) selection = [UISelectionFeedbackGenerator new];
            [selection selectionChanged];
            break;
    }
}

// Rising edges: L1=1 R1=2 Y=4 X=8 B=16. -1 means no extended controller.
extern "C" int RWPad_Poll(float* x, float* y, float* l2, float* r2)
{
    static __weak GCController* lastController;
    static int previousButtons;
    GCController* controller = GCController.current;
    GCExtendedGamepad* pad = controller.extendedGamepad;
    if (pad == nil)
    {
        previousButtons = 0;
        lastController = nil;
        return -1;
    }
    if (lastController != controller)
    {
        previousButtons = 0;
        lastController = controller;
    }

    *x = pad.leftThumbstick.xAxis.value;
    *y = pad.leftThumbstick.yAxis.value;
    *l2 = pad.leftTrigger.value;
    *r2 = pad.rightTrigger.value;
    int buttons = 0;
    if (pad.leftShoulder.pressed) buttons |= 1;
    if (pad.rightShoulder.pressed) buttons |= 2;
    if (pad.buttonY.pressed) buttons |= 4;
    if (pad.buttonX.pressed) buttons |= 8;
    if (pad.buttonB.pressed) buttons |= 16;
    int edges = buttons & ~previousButtons;
    previousButtons = buttons;
    return edges;
}
