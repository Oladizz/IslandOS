using System.Threading;

namespace Windows.UI
{
    public readonly struct Color
    {
        public byte A { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }

        private Color(byte a, byte r, byte g, byte b)
        {
            A = a;
            R = r;
            G = g;
            B = b;
        }

        public static Color FromArgb(byte a, byte r, byte g, byte b) => new Color(a, r, g, b);
    }
}

namespace Microsoft.UI
{
    public static class Colors
    {
        public static Windows.UI.Color White => Windows.UI.Color.FromArgb(255, 255, 255, 255);
    }
}

namespace Microsoft.UI.Xaml
{
    public enum Visibility
    {
        Visible = 0,
        Collapsed = 1
    }
}

namespace Microsoft.UI.Xaml.Media
{
    public sealed class SolidColorBrush
    {
        private static int _allocationCount;
        public static int AllocationCount => Volatile.Read(ref _allocationCount);
        public static void ResetAllocationCount() => Interlocked.Exchange(ref _allocationCount, 0);

        public Windows.UI.Color Color { get; }

        public SolidColorBrush(Windows.UI.Color color)
        {
            Color = color;
            Interlocked.Increment(ref _allocationCount);
        }
    }
}
