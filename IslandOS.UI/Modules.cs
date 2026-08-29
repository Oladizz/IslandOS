using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace IslandOS.UI
{
    public class IslandModules
    {
        private DispatcherTimer _pomodoroTimer;
        private int _pomodoroSecondsRemaining = 25 * 60;

        public IslandModules()
        {
            InitializePomodoro();
        }

        private void InitializePomodoro()
        {
            _pomodoroTimer = new DispatcherTimer();
            _pomodoroTimer.Interval = TimeSpan.FromSeconds(1);
            _pomodoroTimer.Tick += (s, e) =>
            {
                _pomodoroSecondsRemaining--;
                if (_pomodoroSecondsRemaining <= 0)
                {
                    _pomodoroTimer.Stop();
                }
            };
        }

        public void StartPomodoro() => _pomodoroTimer.Start();
        public void PausePomodoro() => _pomodoroTimer.Stop();
        public void ResetPomodoro() { _pomodoroTimer.Stop(); _pomodoroSecondsRemaining = 25 * 60; }
    }
}
