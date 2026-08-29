using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System.Numerics;

namespace IslandOS.UI
{
    public sealed partial class MainWindow : Window
    {
        private Compositor _compositor;
        private Visual _islandVisual;
        private SpringVector3NaturalMotionAnimation _springAnimation;

        public MainWindow()
        {
            this.InitializeComponent();
            
            // Set up transparent, borderless window overlay
            this.ExtendsContentIntoTitleBar = true;
            this.AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;

            // Apply True Translucency (Mica Alt)
            this.SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop() 
            { 
                Kind = Microsoft.UI.Composition.SystemBackdrops.MicaKind.BaseAlt 
            };

            // Window Management: TopMost and NoActivate
            IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            ApplyWindowOverrides(hwnd);

            // Initialize Composition API
            _compositor = ElementCompositionPreview.GetElementVisual(this.PillBorder).Compositor;
            _islandVisual = ElementCompositionPreview.GetElementVisual(this.IslandContainer);

            // Configure the physics for the "Apple-like" fluid spring
            SetupSpringAnimation();
        }

        private void ApplyWindowOverrides(IntPtr hwnd)
        {
            // 1. Make window strictly TOPMOST
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);

            // 2. Prevent Focus Stealing (WS_EX_NOACTIVATE)
            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE);
        }

        // --- Win32 P/Invoke Declarations ---
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;

        // Global Hotkey Constants
        private const int MOD_ALT = 0x0001;
        private const int VK_SPACE = 0x20;
        private const int HOTKEY_ID = 9000;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private void RegisterGlobalHotkey(IntPtr hwnd)
        {
            // Register Alt+Space as the global toggle hotkey
            bool success = RegisterHotKey(hwnd, HOTKEY_ID, MOD_ALT, VK_SPACE);
            if (!success)
            {
                System.Diagnostics.Debug.WriteLine("Failed to register global hotkey. It might be in use.");
            }
            
            // Note: In WinUI 3, we would hook into the subclassed WindowProc to listen for WM_HOTKEY
            // and toggle the Island bounds here.
        }

        private void SetupSpringAnimation()
        {
            _springAnimation = _compositor.CreateSpringVector3Animation();
            
            // The Target property is Scale (X, Y, Z)
            _springAnimation.Target = "Scale";
            
            // Critical Physics Parameters for hyper-smooth Apple-like transitions
            // Low period = fast acceleration. High damping = no chaotic bouncing, just a smooth settle.
            _springAnimation.DampingRatio = 0.82f; 
            _springAnimation.Period = TimeSpan.FromMilliseconds(50); 
        }

        private void PillBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            // Expand the Island (Scale up)
            _springAnimation.FinalValue = new Vector3(3.0f, 6.0f, 1.0f); // Expand width to 600, height to 240
            _islandVisual.StartAnimation("Scale", _springAnimation);
            
            // Fade in content
            var fadeAnimation = _compositor.CreateScalarKeyFrameAnimation();
            fadeAnimation.InsertKeyFrame(1.0f, 1.0f);
            fadeAnimation.Duration = TimeSpan.FromMilliseconds(200);
            ElementCompositionPreview.GetElementVisual(this.ContentGrid).StartAnimation("Opacity", fadeAnimation);
        }

        private void PillBorder_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            // Collapse the Island back to Pill state
            _springAnimation.FinalValue = new Vector3(1.0f, 1.0f, 1.0f);
            _islandVisual.StartAnimation("Scale", _springAnimation);
            
            // Fade out content
            var fadeAnimation = _compositor.CreateScalarKeyFrameAnimation();
            fadeAnimation.InsertKeyFrame(1.0f, 0.0f);
            fadeAnimation.Duration = TimeSpan.FromMilliseconds(150);
            ElementCompositionPreview.GetElementVisual(this.ContentGrid).StartAnimation("Opacity", fadeAnimation);
        }
    }
}
