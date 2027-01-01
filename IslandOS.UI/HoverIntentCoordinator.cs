using System;

namespace IslandOS.UI
{
    public enum HoverDwellDecision
    {
        Ignore = 0,
        RetryDwell = 1,
        Expand = 2
    }

    /// <summary>
    /// Coordinates hover-to-expand dwell timing, pointer velocity gating, and subtle pill swell
    /// so fast cursor sweeps across the collapsed pill never trigger accidental dashboard expansion.
    /// Pure logic with no WinUI/Win32 dependencies.
    /// </summary>
    public sealed class HoverIntentCoordinator
    {
        public const int DefaultDwellDelayMs = 150;
        public const int MinDwellDelayMs = 0;
        public const int MaxDwellDelayMs = 2000;
        public const double DefaultMaxExpandVelocityDipPerSec = 320.0;
        public const double HoverSwellWidthDip = 6.0;
        public const double HoverSwellHeightDip = 2.0;
        public const long StationarySettleWindowMs = 50;

        private int _dwellDelayMs;
        private double _maxExpandVelocityDipPerSec;
        private bool _isDwellActive;
        private bool _isHoverSwellActive;
        private bool _hasPointerSample;
        private double _lastX;
        private double _lastY;
        private long _lastSampleMs;
        private double _recentVelocityDipPerSec;

        public HoverIntentCoordinator(
            int dwellDelayMs = DefaultDwellDelayMs,
            double maxExpandVelocityDipPerSec = DefaultMaxExpandVelocityDipPerSec)
        {
            _dwellDelayMs = ClampDwellDelayMs(dwellDelayMs);
            _maxExpandVelocityDipPerSec = NormalizeMaxVelocity(maxExpandVelocityDipPerSec);
        }

        public int DwellDelayMs
        {
            get => _dwellDelayMs;
            set => _dwellDelayMs = ClampDwellDelayMs(value);
        }

        public double MaxExpandVelocityDipPerSec
        {
            get => _maxExpandVelocityDipPerSec;
            set => _maxExpandVelocityDipPerSec = NormalizeMaxVelocity(value);
        }

        public bool IsDwellActive => _isDwellActive;

        public bool IsHoverSwellActive => _isHoverSwellActive;

        public double RecentVelocityDipPerSec => _recentVelocityDipPerSec;

        public static int ClampDwellDelayMs(int dwellDelayMs)
        {
            return Math.Clamp(dwellDelayMs, MinDwellDelayMs, MaxDwellDelayMs);
        }

        private static double NormalizeMaxVelocity(double velocityDipPerSec)
        {
            if (double.IsNaN(velocityDipPerSec) || double.IsInfinity(velocityDipPerSec) || velocityDipPerSec <= 0.0)
            {
                return DefaultMaxExpandVelocityDipPerSec;
            }
            return velocityDipPerSec;
        }

        /// <summary>
        /// Begins a hover-dwell session when the pointer enters the collapsed pill.
        /// Returns true if hover swell state changed and target pill size should be recalculated.
        /// </summary>
        public bool OnPointerEntered(double xDip, double yDip, long nowMs, bool animationsEnabled)
        {
            bool previousSwell = _isHoverSwellActive;
            _isDwellActive = true;
            _isHoverSwellActive = animationsEnabled;
            _hasPointerSample = true;
            _lastX = xDip;
            _lastY = yDip;
            _lastSampleMs = nowMs;
            _recentVelocityDipPerSec = 0.0;
            return _isHoverSwellActive != previousSwell;
        }

        /// <summary>
        /// Records pointer motion while dwell is active to track pointer speed in DIPs/sec.
        /// </summary>
        public void OnPointerMoved(double xDip, double yDip, long nowMs)
        {
            if (!_isDwellActive)
            {
                return;
            }

            if (!_hasPointerSample)
            {
                _hasPointerSample = true;
                _lastX = xDip;
                _lastY = yDip;
                _lastSampleMs = nowMs;
                _recentVelocityDipPerSec = 0.0;
                return;
            }

            long dtMs = nowMs - _lastSampleMs;
            double dx = xDip - _lastX;
            double dy = yDip - _lastY;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));

            if (dtMs <= 0)
            {
                if (dist > 0.0)
                {
                    _lastX = xDip;
                    _lastY = yDip;
                }
                return;
            }

            double instantVelocity = dist / (dtMs / 1000.0);
            _recentVelocityDipPerSec = _recentVelocityDipPerSec > 0.0 && dtMs < StationarySettleWindowMs
                ? (_recentVelocityDipPerSec * 0.4) + (instantVelocity * 0.6)
                : instantVelocity;

            _lastX = xDip;
            _lastY = yDip;
            _lastSampleMs = nowMs;
        }

        /// <summary>
        /// Evaluates whether the collapsed pill should expand when the dwell timer elapses.
        /// </summary>
        public HoverDwellDecision EvaluateDwellElapsed(
            double xDip,
            double yDip,
            long nowMs,
            bool isPointerStillInside)
        {
            if (!_isDwellActive)
            {
                return HoverDwellDecision.Ignore;
            }

            if (!isPointerStillInside)
            {
                Cancel();
                return HoverDwellDecision.Ignore;
            }

            double effectiveVelocity = 0.0;
            if (_hasPointerSample)
            {
                long dtMs = nowMs - _lastSampleMs;
                double dx = xDip - _lastX;
                double dy = yDip - _lastY;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));

                if (dtMs > 0)
                {
                    double tailVelocity = dist / (dtMs / 1000.0);
                    if (dtMs >= StationarySettleWindowMs && tailVelocity <= _maxExpandVelocityDipPerSec)
                    {
                        // Cursor has rested or slowed down over the settle window.
                        effectiveVelocity = tailVelocity;
                    }
                    else
                    {
                        effectiveVelocity = Math.Max(_recentVelocityDipPerSec, tailVelocity);
                    }
                }
                else
                {
                    effectiveVelocity = _recentVelocityDipPerSec;
                }
            }

            if (effectiveVelocity > _maxExpandVelocityDipPerSec)
            {
                // Pointer is still sweeping quickly across the pill; defer expansion and re-sample.
                _hasPointerSample = true;
                _lastX = xDip;
                _lastY = yDip;
                _lastSampleMs = nowMs;
                _recentVelocityDipPerSec = 0.0;
                return HoverDwellDecision.RetryDwell;
            }

            _isDwellActive = false;
            _isHoverSwellActive = false;
            _hasPointerSample = false;
            _recentVelocityDipPerSec = 0.0;
            return HoverDwellDecision.Expand;
        }

        /// <summary>
        /// Cancels any active hover dwell and swell state.
        /// Returns true if hover swell was active and the pill size should revert.
        /// </summary>
        public bool Cancel()
        {
            bool hadSwell = _isHoverSwellActive;
            _isDwellActive = false;
            _isHoverSwellActive = false;
            _hasPointerSample = false;
            _recentVelocityDipPerSec = 0.0;
            return hadSwell;
        }

        /// <summary>
        /// Applies the subtle hover-swell offset (+6 DIPs width, +2 DIPs height) when active.
        /// </summary>
        public (double WidthDip, double HeightDip) GetTargetSizeWithSwell(double baseWidthDip, double baseHeightDip)
        {
            if (!_isHoverSwellActive)
            {
                return (baseWidthDip, baseHeightDip);
            }

            return (baseWidthDip + HoverSwellWidthDip, baseHeightDip + HoverSwellHeightDip);
        }
    }
}
