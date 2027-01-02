using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using IslandOS.UI.Accessibility;
using IslandOS.UI.Controls;
using WinRT.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Control;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.System;

namespace IslandOS.UI
{
    // ====================================================================
    // DATA MODELS
    // ====================================================================
    public partial class CalendarEventItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string TimeText { get; set; }
        public string MeetingUrl { get; set; }
        public SolidColorBrush ColorBrush { get; set; }
        public string TagText { get; set; }
        public Visibility TagVisibility =>
            !string.IsNullOrEmpty(TagText) && CalendarMeetingHelper.TryParseAllowedMeetingUri(MeetingUrl, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
        public string DeleteAccessibleName => string.IsNullOrWhiteSpace(Title)
            ? "Delete event"
            : $"Delete event: {Title}";
    }

    public partial class ShelfCardItem : INotifyPropertyChanged
    {
        public bool IsAddTile { get; private set; }
        public bool IsImageFile { get; private set; }
        public string FilePath { get; private set; } = string.Empty;
        public string FileName { get; private set; } = string.Empty;
        public string ExtensionLabel { get; private set; } = "FILE";
        public string ToolTipText { get; private set; } = string.Empty;
        public string OpenAutomationName { get; private set; } = string.Empty;
        public string RemoveAutomationName { get; private set; } = string.Empty;
        public string MoreActionsAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "More actions for shelf file"
            : $"More actions for {FileName}";
        public string CopyAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "Copy file from shelf"
            : $"Copy {FileName} to clipboard";
        public string RemoveAccessibleName => string.IsNullOrWhiteSpace(FileName)
            ? "Remove file from shelf"
            : $"Remove {FileName} from shelf";
        public string ThumbnailAccessibleName => _thumbnail != null && !string.IsNullOrWhiteSpace(FileName)
            ? $"Preview of {FileName}"
            : string.Empty;
        public AccessibilityView ThumbnailAccessibilityView => _thumbnail != null && !string.IsNullOrWhiteSpace(FileName)
            ? AccessibilityView.Content
            : AccessibilityView.Raw;

        private BitmapImage _thumbnail;
        public BitmapImage Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    Notify(nameof(Thumbnail));
                    Notify(nameof(ThumbnailAccessibleName));
                    Notify(nameof(ThumbnailAccessibilityView));
                }
            }
        }

        public static ShelfCardItem CreateFile(string path)
        {
            string fileName = Path.GetFileName(path);
            string ext = Path.GetExtension(path)?.TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrEmpty(ext))
            {
                ext = "FILE";
            }

            return new ShelfCardItem
            {
                IsAddTile = false,
                IsImageFile = ShelfFileActionService.IsSupportedImageFile(path),
                FilePath = path,
                FileName = fileName,
                ExtensionLabel = ext,
                ToolTipText = $"{fileName}\nClick to open • Drag out to copy • Right-click for more actions",
                OpenAutomationName = $"Open {fileName}",
                RemoveAutomationName = $"Remove {fileName} from Shelf"
            };
        }

        public static ShelfCardItem CreateAddTile()
        {
            return new ShelfCardItem
            {
                IsAddTile = true
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }

    public sealed partial class ShelfItemTemplateSelector : DataTemplateSelector
    {
        public DataTemplate FileCardTemplate { get; set; }
        public DataTemplate AddTileTemplate { get; set; }

        protected override DataTemplate SelectTemplateCore(object item)
        {
            return item is ShelfCardItem card && card.IsAddTile
                ? AddTileTemplate
                : FileCardTemplate;
        }

        protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
            => SelectTemplateCore(item);
    }

    public partial class RelayCommand : System.Windows.Input.ICommand
    {
        private readonly Action<object> _execute;
        public RelayCommand(Action<object> execute) => _execute = execute;
        public bool CanExecute(object parameter) => true;
        public event EventHandler CanExecuteChanged { add { } remove { } }
        public void Execute(object parameter) => _execute(parameter);
    }
}
