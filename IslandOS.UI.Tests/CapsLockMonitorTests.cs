using IslandOS.UI;
using Xunit;

namespace IslandOS.UI.Tests
{
    public sealed class CapsLockMonitorTests
    {
        [Fact]
        public void ShouldDispatchCapsLock_ReturnsTrueOnlyForKeyboardCapsLockKey()
        {
            Assert.True(CapsLockMonitor.ShouldDispatchCapsLock(
                CapsLockMonitor.RIM_TYPEKEYBOARD,
                CapsLockMonitor.VK_CAPITAL));
        }

        [Theory]
        [InlineData(0u, (ushort)0x14)] // RIM_TYPEMOUSE with VK_CAPITAL value
        [InlineData(2u, (ushort)0x14)] // RIM_TYPEHID with VK_CAPITAL value
        [InlineData(1u, (ushort)0x41)] // 'A'
        [InlineData(1u, (ushort)0x20)] // Space
        [InlineData(1u, (ushort)0x0D)] // Enter
        [InlineData(1u, (ushort)0x10)] // Shift
        [InlineData(1u, (ushort)0x11)] // Ctrl
        [InlineData(1u, (ushort)0x1B)] // Escape
        public void ShouldDispatchCapsLock_DiscardsNonCapsLockAndNonKeyboardEvents(uint rawInputType, ushort vKey)
        {
            Assert.False(CapsLockMonitor.ShouldDispatchCapsLock(rawInputType, vKey));
        }

        [Fact]
        public void SixtySecondTypingBurst_ProducesZeroUiDispatchesForNonCapsLockKeys()
        {
            const int typingSeconds = 60;
            const int keysPerSecond = 15;
            int uiThreadDispatches = 0;

            ushort[] commonKeys = { 0x41, 0x45, 0x49, 0x4F, 0x55, 0x20, 0x08, 0x0D, 0x10 };
            for (int i = 0; i < typingSeconds * keysPerSecond; i++)
            {
                ushort vKey = commonKeys[i % commonKeys.Length];
                if (CapsLockMonitor.ShouldDispatchCapsLock(CapsLockMonitor.RIM_TYPEKEYBOARD, vKey))
                {
                    uiThreadDispatches++;
                }
            }

            Assert.Equal(0, uiThreadDispatches);
        }
    }
}
