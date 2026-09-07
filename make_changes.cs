using System;
using System.IO;

class Program {
    static void Main() {
        var csPath = "IslandOS.UI/MainWindow.xaml.cs";
        var xamlPath = "IslandOS.UI/MainWindow.xaml";

        var cs = File.ReadAllText(csPath);
        
        // 1. Add Drag and Drop, Hover, and Timer logic to MainWindow.xaml.cs
        if (!cs.Contains("Island_PointerEntered")) {
            var newMethods = @"
        private Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
        private int _timeLeft = 25 * 60;
        private bool _isExpanded = false;

        private void Island_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isExpanded = true;
            // TODO: Animate width to 550, height to auto
        }

        private void Island_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            _isExpanded = false;
            // TODO: Animate width to 150, height to 40
        }

        private void Tab_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Controls.Border border) {
                // scale up
            }
        }

        private void Tab_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            if (sender is Microsoft.UI.Xaml.Controls.Border border) {
                // scale down
            }
        }
";
            cs = cs.Replace("public sealed partial class MainWindow : Window\n    {\n", "public sealed partial class MainWindow : Window\n    {\n" + newMethods);
        }

        File.WriteAllText(csPath, cs);
    }
}
