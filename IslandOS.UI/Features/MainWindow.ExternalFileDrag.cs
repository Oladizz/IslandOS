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
    public sealed partial class MainWindow
    {
        private readonly GlobalFileDragPolicy _externalFileDragPolicy = new GlobalFileDragPolicy();
        private GlobalFileDragMonitor _globalFileDragMonitor;
        private int _externalDragGeneration;

        private void InitializeGlobalFileDragMonitor()
        {
            if (_hardwareMonitorsDisposed || Program.IsSmokeTest || _globalFileDragMonitor != null)
            {
                return;
            }

            try
            {
                _globalFileDragMonitor = new GlobalFileDragMonitor();
                _globalFileDragMonitor.DragStarted += OnGlobalFileDragStarted;
                _globalFileDragMonitor.DragEnded += OnGlobalFileDragEnded;
                _globalFileDragMonitor.Start();
            }
            catch (Exception ex)
            {
                UiExceptionGuard.LogException("MainWindow.InitializeGlobalFileDragMonitor failed", ex);
            }
        }

        private void DisposeGlobalFileDragMonitor()
        {
            Interlocked.Increment(ref _externalDragGeneration);
            try
            {
                if (_globalFileDragMonitor != null)
                {
                    _globalFileDragMonitor.DragStarted -= OnGlobalFileDragStarted;
                    _globalFileDragMonitor.DragEnded -= OnGlobalFileDragEnded;
                    _globalFileDragMonitor.Dispose();
                    _globalFileDragMonitor = null;
                }
            }
            catch { }
            _externalFileDragPolicy.Reset();
        }

        private void OnGlobalFileDragStarted()
        {
            int generation = Interlocked.Increment(ref _externalDragGeneration);
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (_hardwareMonitorsDisposed || generation != Volatile.Read(ref _externalDragGeneration))
                    {
                        return;
                    }

                    ExternalDragAction action = _externalFileDragPolicy.OnExternalDragStarted(
                        isExpanded: _isExpanded,
                        activeTab: _activeTab,
                        isHidden: _isHidden,
                        isDraggingFromShelf: _isDraggingFromShelf,
                        isDraggingWindow: _isDraggingWindow,
                        isRecordingActive: _isRecordingActive,
                        isVoiceListeningActive: _isVoiceListeningActive,
                        hasOpenPopups: HasOpenPopups());

                    if (action == ExternalDragAction.None)
                    {
                        return;
                    }

                    CancelPendingHoverExpand(recalculateSize: false);
                    CancelPendingDragDwell();
                    EnsureShelfHydrated();

                    if (action == ExternalDragAction.ExpandToShelf)
                    {
                        ExpandIsland(GlobalFileDragPolicy.ShelfTabName, IslandActivationSource.PointerHover);
                    }
                    else if (action == ExternalDragAction.SwitchToShelf)
                    {
                        _activeTab = GlobalFileDragPolicy.ShelfTabName;
                        SelectTabUI(GlobalFileDragPolicy.ShelfTabName);
                        RecalculateTargetSize();
                    }
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException("MainWindow.OnGlobalFileDragStarted failed", ex);
                }
            });
        }

        private void OnGlobalFileDragEnded()
        {
            int generation = Interlocked.Increment(ref _externalDragGeneration);
            _ = HandleGlobalFileDragEndedAfterGraceAsync(generation);
        }

        private async Task HandleGlobalFileDragEndedAfterGraceAsync(int generation)
        {
            try
            {
                // Allow WinUI Drop handler to run and set DroppedOnShelf when SysDragImage closes right before Drop.
                await Task.Delay(120).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (generation != Volatile.Read(ref _externalDragGeneration))
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (_hardwareMonitorsDisposed || generation != Volatile.Read(ref _externalDragGeneration))
                    {
                        return;
                    }

                    string previousTab = _externalFileDragPolicy.PreviousTab;
                    bool isPointerInside = GetCursorPos(out POINT pt)
                        && IslandLayoutMath.IsPointInsidePillBounds(pt.X, pt.Y, _windowX, _windowY, _windowW, _windowH);

                    ExternalDragEndAction endAction = _externalFileDragPolicy.OnExternalDragEnded(
                        isExpanded: _isExpanded,
                        activeTab: _activeTab,
                        isPointerInsideIsland: isPointerInside);

                    if (endAction == ExternalDragEndAction.CollapseIsland)
                    {
                        CollapseIsland(restorePreviousFocus: false, collapsedByOutsideClick: false);
                    }
                    else if (endAction == ExternalDragEndAction.RestorePreviousTab
                        && !string.IsNullOrWhiteSpace(previousTab))
                    {
                        _activeTab = previousTab;
                        SelectTabUI(previousTab);
                        RecalculateTargetSize();
                    }
                }
                catch (Exception ex)
                {
                    UiExceptionGuard.LogException("MainWindow.OnGlobalFileDragEnded failed", ex);
                }
            });
        }

        private void RootLayout_DragOver(object sender, DragEventArgs e)
        {
            bool accept = ShelfDragDwellCoordinator.ShouldAcceptDragPayload(
                _isDraggingFromShelf,
                hasDataView: e.DataView != null,
                containsStorageItems: HasStorageItemsPayload(e.DataView));
            e.AcceptedOperation = accept ? DataPackageOperation.Copy : DataPackageOperation.None;

            if (accept && e.DragUIOverride != null)
            {
                e.DragUIOverride.Caption = "Add to Shelf";
                e.DragUIOverride.IsCaptionVisible = true;
                e.DragUIOverride.IsContentVisible = true;
                e.DragUIOverride.IsGlyphVisible = true;
            }
        }

        private void RootLayout_Drop(object sender, DragEventArgs e)
        {
            if (e.Handled || _isDraggingFromShelf || !HasStorageItemsPayload(e.DataView))
            {
                return;
            }

            e.Handled = true;
            _externalFileDragPolicy.NotifyDroppedOnShelf();
            EnsureShelfHydrated();

            if (!_isExpanded)
            {
                ExpandIsland(GlobalFileDragPolicy.ShelfTabName, IslandActivationSource.PointerHover);
            }
            else if (!string.Equals(_activeTab, GlobalFileDragPolicy.ShelfTabName, StringComparison.Ordinal))
            {
                _activeTab = GlobalFileDragPolicy.ShelfTabName;
                SelectTabUI(GlobalFileDragPolicy.ShelfTabName);
                RecalculateTargetSize();
            }

            Shelf_Drop(sender, e);
        }
    }
}
