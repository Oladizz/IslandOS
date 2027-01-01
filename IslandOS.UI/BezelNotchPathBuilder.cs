using System;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Windows.Graphics;
using WinRT;

namespace IslandOS.UI
{
    /// <summary>
    /// Lightweight Direct2D-backed builder that creates a <see cref="CompositionPath"/> with flat top corners
    /// and smooth rounded bottom corners for <see cref="CollapsedShellStyle.TopBezelNotch"/> without requiring Win2D.
    /// </summary>
    internal sealed partial class BezelNotchPathBuilder : IDisposable
    {
        private static readonly Guid IidID2D1Factory = new("06152247-6f50-465a-9245-118bfd3b6007");
        private static readonly Guid IidID2D1Geometry = new("2cd906a1-12e2-11dc-9fed-001143a055f9");
        private static readonly Guid IidIGeometrySource2D = new("CAFF7902-670C-4181-A624-DA777203B845");

        private const int D2D1FactoryTypeSingleThreaded = 0;
        private const int D2D1FigureBeginFilled = 0;
        private const int D2D1FigureEndClosed = 1;
        private const int HResultOk = 0;
        private const int HResultFail = unchecked((int)0x80004005);
        private const int HResultNotImpl = unchecked((int)0x80004001);

        private ID2D1Factory _factory;
        private bool _factoryInitFailed;
        private bool _disposed;

        [DllImport("d2d1.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int D2D1CreateFactory(
            int factoryType,
            ref Guid riid,
            IntPtr pFactoryOptions,
            out IntPtr ppIFactory);

        public CompositionPath TryCreateNotchPath(float widthDip, float heightDip, float bottomRadiusDip)
        {
            if (_disposed || _factoryInitFailed)
            {
                return null;
            }

            try
            {
                BezelNotchPathGeometryData geometryData = IslandLayoutMath.ComputeBezelNotchPathGeometry(
                    widthDip,
                    heightDip,
                    bottomRadiusDip);

                var managedSource = new NotchGeometrySource(this, geometryData);
                IntPtr unk = Marshal.GetIUnknownForObject(managedSource);
                try
                {
                    Guid iid = IidIGeometrySource2D;
                    int hr = Marshal.QueryInterface(unk, ref iid, out IntPtr geomSourcePtr);
                    if (hr < 0 || geomSourcePtr == IntPtr.Zero)
                    {
                        return null;
                    }

                    try
                    {
                        IGeometrySource2D projectedSource = MarshalInterface<IGeometrySource2D>.FromAbi(geomSourcePtr);
                        return new CompositionPath(projectedSource);
                    }
                    finally
                    {
                        Marshal.Release(geomSourcePtr);
                    }
                }
                finally
                {
                    Marshal.Release(unk);
                }
            }
            catch
            {
                return null;
            }
        }

        private ID2D1Factory EnsureFactory()
        {
            if (_factory != null)
            {
                return _factory;
            }

            if (_factoryInitFailed || _disposed)
            {
                return null;
            }

            Guid iid = IidID2D1Factory;
            int hr = D2D1CreateFactory(D2D1FactoryTypeSingleThreaded, ref iid, IntPtr.Zero, out IntPtr factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero)
            {
                _factoryInitFailed = true;
                return null;
            }

            try
            {
                _factory = (ID2D1Factory)Marshal.GetObjectForIUnknown(factoryPtr);
                return _factory;
            }
            catch
            {
                _factoryInitFailed = true;
                return null;
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }

        private int BuildGeometryPointer(ID2D1Factory factory, BezelNotchPathGeometryData data, out IntPtr geometryPtr)
        {
            geometryPtr = IntPtr.Zero;
            if (factory == null)
            {
                return HResultFail;
            }

            ID2D1PathGeometry pathGeometry = null;
            ID2D1GeometrySink sink = null;
            try
            {
                int hr = factory.CreatePathGeometry(out pathGeometry);
                if (hr < 0 || pathGeometry == null)
                {
                    return hr < 0 ? hr : HResultFail;
                }

                hr = pathGeometry.Open(out sink);
                if (hr < 0 || sink == null)
                {
                    return hr < 0 ? hr : HResultFail;
                }

                // Flat top edge from (0, 0) to (W, 0)
                sink.BeginFigure(new D2D1Point2F(0f, 0f), D2D1FigureBeginFilled);
                sink.AddLine(new D2D1Point2F(data.WidthDip, 0f));

                if (data.BottomRadiusDip > 0.01f)
                {
                    // Right vertical edge down to bottom-right curve start
                    sink.AddLine(new D2D1Point2F(data.WidthDip, data.RightEdgeEndY));

                    // Bottom-right quarter-circle cubic Bezier
                    var brBezier = new D2D1BezierSegment(
                        new D2D1Point2F(data.BottomRightCp1X, data.BottomRightCp1Y),
                        new D2D1Point2F(data.BottomRightCp2X, data.BottomRightCp2Y),
                        new D2D1Point2F(data.BottomRightEndX, data.BottomRightEndY));
                    sink.AddBezier(ref brBezier);

                    // Bottom horizontal edge
                    sink.AddLine(new D2D1Point2F(data.BottomLeftStartX, data.BottomLeftStartY));

                    // Bottom-left quarter-circle cubic Bezier
                    var blBezier = new D2D1BezierSegment(
                        new D2D1Point2F(data.BottomLeftCp1X, data.BottomLeftCp1Y),
                        new D2D1Point2F(data.BottomLeftCp2X, data.BottomLeftCp2Y),
                        new D2D1Point2F(data.BottomLeftEndX, data.BottomLeftEndY));
                    sink.AddBezier(ref blBezier);
                }
                else
                {
                    sink.AddLine(new D2D1Point2F(data.WidthDip, data.HeightDip));
                    sink.AddLine(new D2D1Point2F(0f, data.HeightDip));
                }

                sink.EndFigure(D2D1FigureEndClosed);
                hr = sink.Close();
                if (hr < 0)
                {
                    return hr;
                }

                IntPtr unk = Marshal.GetIUnknownForObject(pathGeometry);
                try
                {
                    Guid geomIid = IidID2D1Geometry;
                    return Marshal.QueryInterface(unk, ref geomIid, out geometryPtr);
                }
                finally
                {
                    Marshal.Release(unk);
                }
            }
            finally
            {
                if (sink != null)
                {
                    Marshal.ReleaseComObject(sink);
                }
                if (pathGeometry != null)
                {
                    Marshal.ReleaseComObject(pathGeometry);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_factory != null)
            {
                try { Marshal.ReleaseComObject(_factory); } catch { }
                _factory = null;
            }
        }

        private sealed class NotchGeometrySource : IGeometrySource2DCom, IGeometrySource2DInterop
        {
            private readonly BezelNotchPathBuilder _owner;
            private readonly BezelNotchPathGeometryData _data;

            public NotchGeometrySource(BezelNotchPathBuilder owner, BezelNotchPathGeometryData data)
            {
                _owner = owner;
                _data = data;
            }

            public int GetIids(out uint iidCount, out IntPtr iids)
            {
                iidCount = 0;
                iids = IntPtr.Zero;
                return HResultOk;
            }

            public int GetRuntimeClassName(out IntPtr className)
            {
                className = IntPtr.Zero;
                return HResultNotImpl;
            }

            public int GetTrustLevel(out int trustLevel)
            {
                trustLevel = 0; // BaseTrust
                return HResultOk;
            }

            public int GetGeometry(out IntPtr value)
            {
                ID2D1Factory factory = _owner.EnsureFactory();
                return _owner.BuildGeometryPointer(factory, _data, out value);
            }

            public int TryGetGeometryUsingFactory(IntPtr factoryPtr, out IntPtr value)
            {
                value = IntPtr.Zero;
                if (factoryPtr == IntPtr.Zero)
                {
                    return GetGeometry(out value);
                }

                try
                {
                    if (Marshal.GetObjectForIUnknown(factoryPtr) is ID2D1Factory externalFactory)
                    {
                        return _owner.BuildGeometryPointer(externalFactory, _data, out value);
                    }
                }
                catch
                {
                }

                return GetGeometry(out value);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct D2D1Point2F
        {
            public readonly float X;
            public readonly float Y;

            public D2D1Point2F(float x, float y)
            {
                X = x;
                Y = y;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D2D1BezierSegment
        {
            public D2D1Point2F Point1;
            public D2D1Point2F Point2;
            public D2D1Point2F Point3;

            public D2D1BezierSegment(D2D1Point2F point1, D2D1Point2F point2, D2D1Point2F point3)
            {
                Point1 = point1;
                Point2 = point2;
                Point3 = point3;
            }
        }

        [ComImport]
        [Guid("CAFF7902-670C-4181-A624-DA777203B845")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGeometrySource2DCom
        {
            [PreserveSig] int GetIids(out uint iidCount, out IntPtr iids);
            [PreserveSig] int GetRuntimeClassName(out IntPtr className);
            [PreserveSig] int GetTrustLevel(out int trustLevel);
        }

        [ComImport]
        [Guid("0657AF73-53FD-47CF-84FF-C8492D2A80A3")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGeometrySource2DInterop
        {
            [PreserveSig] int GetGeometry(out IntPtr value);
            [PreserveSig] int TryGetGeometryUsingFactory(IntPtr factory, out IntPtr value);
        }

        [ComImport]
        [Guid("06152247-6f50-465a-9245-118bfd3b6007")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ID2D1Factory
        {
            [PreserveSig] int ReloadSystemMetrics();
            [PreserveSig] void GetDesktopDpi(out float dpiX, out float dpiY);
            [PreserveSig] int CreateRectangleGeometry(IntPtr rectangle, out IntPtr rectangleGeometry);
            [PreserveSig] int CreateRoundedRectangleGeometry(IntPtr roundedRectangle, out IntPtr roundedRectangleGeometry);
            [PreserveSig] int CreateEllipseGeometry(IntPtr ellipse, out IntPtr ellipseGeometry);
            [PreserveSig] int CreateGeometryGroup(int fillMode, IntPtr geometries, uint geometriesCount, out IntPtr geometryGroup);
            [PreserveSig] int CreateTransformedGeometry(IntPtr sourceGeometry, IntPtr transform, out IntPtr transformedGeometry);
            [PreserveSig] int CreatePathGeometry(out ID2D1PathGeometry pathGeometry);
        }

        [ComImport]
        [Guid("2cd906a5-12e2-11dc-9fed-001143a055f9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ID2D1PathGeometry
        {
            // ID2D1Resource
            [PreserveSig] void GetFactory(out IntPtr factory);

            // ID2D1Geometry (13 methods)
            [PreserveSig] int GetBounds(IntPtr worldTransform, IntPtr bounds);
            [PreserveSig] int GetWidenedBounds(float strokeWidth, IntPtr strokeStyle, IntPtr worldTransform, float flatteningTolerance, IntPtr bounds);
            [PreserveSig] int StrokeContainsPoint(D2D1Point2F point, float strokeWidth, IntPtr strokeStyle, IntPtr worldTransform, float flatteningTolerance, out int contains);
            [PreserveSig] int FillContainsPoint(D2D1Point2F point, IntPtr worldTransform, float flatteningTolerance, out int contains);
            [PreserveSig] int CompareWithGeometry(IntPtr inputGeometry, IntPtr inputGeometryTransform, float flatteningTolerance, out int relation);
            [PreserveSig] int Simplify(int simplificationOption, IntPtr worldTransform, float flatteningTolerance, IntPtr geometrySink);
            [PreserveSig] int Tessellate(IntPtr worldTransform, float flatteningTolerance, IntPtr tessellationSink);
            [PreserveSig] int CombineWithGeometry(IntPtr inputGeometry, int combineMode, IntPtr inputGeometryTransform, float flatteningTolerance, IntPtr geometrySink);
            [PreserveSig] int Outline(IntPtr worldTransform, float flatteningTolerance, IntPtr geometrySink);
            [PreserveSig] int ComputeArea(IntPtr worldTransform, float flatteningTolerance, out float area);
            [PreserveSig] int ComputeLength(IntPtr worldTransform, float flatteningTolerance, out float length);
            [PreserveSig] int ComputePointAtLength(float length, IntPtr worldTransform, float flatteningTolerance, IntPtr point, IntPtr unitTangentVector);
            [PreserveSig] int Widen(float strokeWidth, IntPtr strokeStyle, IntPtr worldTransform, float flatteningTolerance, IntPtr geometrySink);

            // ID2D1PathGeometry
            [PreserveSig] int Open(out ID2D1GeometrySink geometrySink);
            [PreserveSig] int Stream(IntPtr geometrySink);
            [PreserveSig] int GetSegmentCount(out uint count);
            [PreserveSig] int GetFigureCount(out uint count);
        }

        [ComImport]
        [Guid("2cd9069f-12e2-11dc-9fed-001143a055f9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ID2D1GeometrySink
        {
            // ID2D1SimplifiedGeometrySink (7 methods)
            [PreserveSig] void SetFillMode(int fillMode);
            [PreserveSig] void SetSegmentFlags(int vertexFlags);
            [PreserveSig] void BeginFigure(D2D1Point2F startPoint, int figureBegin);
            [PreserveSig] void AddLines(IntPtr points, uint pointsCount);
            [PreserveSig] void AddBeziers(IntPtr beziers, uint beziersCount);
            [PreserveSig] void EndFigure(int figureEnd);
            [PreserveSig] int Close();

            // ID2D1GeometrySink
            [PreserveSig] void AddLine(D2D1Point2F point);
            [PreserveSig] void AddBezier(ref D2D1BezierSegment bezier);
        }
    }
}
