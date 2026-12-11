// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2020-2026, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE.txt in the project root for license information.
// ---------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Notepads.Infrastructure.Diagnostics;
using Notepads.Presentation.Helpers;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Display;
using Windows.Graphics.Effects;
using Windows.Graphics.Imaging;
using Windows.System.Power;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace Notepads.Presentation.Theming;

public sealed partial class HostBackdropAcrylicBrush : XamlCompositionBrushBase, IDisposable
{
    private static readonly DependencyProperty TintOpacityProperty = DependencyProperty.Register(
        nameof(TintOpacity),
        typeof(float),
        typeof(HostBackdropAcrylicBrush),
        new PropertyMetadata(0.0f, OnTintOpacityChanged)
    );

    public float TintOpacity
    {
        get => (float)GetValue(TintOpacityProperty);
        set => SetValue(TintOpacityProperty, value);
    }

    private static void OnTintOpacityChanged(DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not HostBackdropAcrylicBrush brush) return;

        if (brush.CompositionBrush is CompositionEffectBrush)
        {
            TintOpacityToArithmeticCompositeEffectSourceAmount((float)args.NewValue,
                _acrylicTintOpacityMinThreshold,
                out var source1Amount,
                out var source2Amount);
            brush.CompositionBrush?.Properties.InsertScalar("LuminosityBlender.Source1Amount", source1Amount);
            brush.CompositionBrush?.Properties.InsertScalar("LuminosityBlender.Source2Amount", source2Amount);
        }
        else if (brush.CompositionBrush is CompositionColorBrush)
        {
            // Do nothing since we are falling back to CompositionColorBrush here
            // TintOpacity only applies to the CompositionEffectBrush we created
        }
    }

    private static readonly DependencyProperty LuminosityColorProperty = DependencyProperty.Register(
        nameof(LuminosityColor),
        typeof(Color),
        typeof(HostBackdropAcrylicBrush),
        new PropertyMetadata(Colors.Transparent, OnLuminosityColorChanged)
    );

    public Color LuminosityColor
    {
        get => (Color)GetValue(LuminosityColorProperty);
        set => SetValue(LuminosityColorProperty, value);
    }

    private static void OnLuminosityColorChanged(DependencyObject dependencyObject,
        DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not HostBackdropAcrylicBrush brush) return;

        switch (brush.CompositionBrush)
        {
            case CompositionEffectBrush _
                when brush.CompositionBrush?.Properties.TryGetColor("LuminosityColor.Color", out var currentColor)
                     == CompositionGetValueStatus.Succeeded:
                {
                    using var easing = brush.CompositionBrush.Compositor.CreateLinearEasingFunction();
                    using var animation = brush.CompositionBrush.Compositor.CreateColorKeyFrameAnimation();
                    animation.InsertKeyFrame(0.0f, currentColor);
                    animation.InsertKeyFrame(1.0f, (Color)args.NewValue, easing);
                    animation.Duration = TimeSpan.FromMilliseconds(167);
                    brush.CompositionBrush.StartAnimation("LuminosityColor.Color", animation);
                    break;
                }
            case CompositionEffectBrush _:
                brush.CompositionBrush?.Properties.InsertColor("LuminosityColor.Color", (Color)args.NewValue);
                break;
            case CompositionColorBrush colorBrush:
                colorBrush.Color = (Color)args.NewValue;
                break;
        }
    }

    public Uri NoiseTextureUri { get; set; }

    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "Queued rebuild and cleanup operations may still call WaitAsync and Release after disposal; no wait handle is created, and the semaphore is collected with their owner.")]
    private readonly SemaphoreSlim _semaphoreSlim = new(1);

    private readonly UISettings UISettings = new();

    private const float _acrylicTintOpacityMinThreshold = 0.35f;

    private volatile bool _connected;
    private volatile bool _disposed;
    private bool _eventsBound;
    private int _generation;
    private BrushResources _resources;

    private bool IsCurrent(int generation) => _connected && !_disposed && generation == _generation;

    protected override void OnConnected()
    {
        if (_disposed) return;
        _connected = true;
        var generation = ++_generation;
        try { BindSystemEvents(); }
        catch (Exception error) { LoggingService.LogException(error); }
        _ = BuildInternalAsync(generation);
        base.OnConnected();
    }

    protected override void OnDisconnected()
    {
        RetireConnection();
        base.OnDisconnected();
    }

    private void BindSystemEvents()
    {
        if (_eventsBound) return;
        _eventsBound = true;
        PowerManager.EnergySaverStatusChanged += OnEnergySaverStatusChanged;
        UISettings.AdvancedEffectsEnabledChanged += OnAdvancedEffectsEnabledChanged;
    }

    private void RetireConnection()
    {
        // Retire synchronously, before a queued system callback or image load
        // can publish another graph or re-register a static event handler.
        _connected = false;
        var generation = ++_generation;
        if (_eventsBound)
        {
            _eventsBound = false;
            try { PowerManager.EnergySaverStatusChanged -= OnEnergySaverStatusChanged; }
            catch (Exception error) { LoggingService.LogException(error); }
            try { UISettings.AdvancedEffectsEnabledChanged -= OnAdvancedEffectsEnabledChanged; }
            catch (Exception error) { LoggingService.LogException(error); }
        }
        _ = ClearResourcesAsync(generation);
    }

    private async Task ClearResourcesAsync(int generation)
    {
        await _semaphoreSlim.WaitAsync();
        try
        {
            if (_generation == generation && !_connected)
            {
                var previous = _resources;
                _resources = null;
                try { CompositionBrush = null; }
                finally { previous?.Dispose(); }
            }
        }
        catch (Exception error) { LoggingService.LogException(error); }
        finally { _semaphoreSlim.Release(); }
    }

    private async Task BuildInternalAsync(int generation)
    {
        await _semaphoreSlim.WaitAsync();
        BrushResources next = null;
        try
        {
            if (!IsCurrent(generation)) return;
            Task pause = null;
            BeforeAcrylicResourcesCreated(ref pause);
            if (pause != null) await pause;
            if (!IsCurrent(generation)) return;
            var compositor = Window.Current?.Compositor;
            if (compositor == null) return;
            try
            {
                if (PowerManager.EnergySaverStatus == EnergySaverStatus.On || !UISettings.AdvancedEffectsEnabled)
                {
                    next = new BrushResources();
                    next.Brush = next.Own(compositor.CreateColorBrush(LuminosityColor));
                    Task propertyPause = null;
                    AfterAcrylicPropertiesCaptured(false, ref propertyPause);
                    if (propertyPause != null) await propertyPause;
                }
                else next = await BuildHostBackdropAcrylicBrushInternalAsync(compositor, generation);
            }
            catch (OperationCanceledException) when (!IsCurrent(generation)) { return; }
            catch (Exception error)
            {
                LoggingService.LogException(error);
                if (!IsCurrent(generation)) return;
                next?.Dispose();
                next = new BrushResources();
                next.Brush = next.Own(compositor.CreateColorBrush(LuminosityColor));
            }
            if (!IsCurrent(generation)) return;
            // Image work yields after the effect graph captured these values.
            // A live DP change updates the previous graph, so refresh the new
            // graph from current properties at its final publication boundary.
            ApplyCurrentProperties(next.Brush);
            ReplaceResources(next);
            next = null;
            AfterAcrylicResourcesPublished(generation);
        }
        catch (Exception error) { LoggingService.LogException(error); }
        finally { next?.Dispose(); _semaphoreSlim.Release(); }
    }

    partial void BeforeAcrylicResourcesCreated(ref Task pause);
    partial void AfterAcrylicResourcesPublished(int generation);
    partial void AfterAcrylicPropertiesCaptured(bool effects, ref Task pause);

    private void ApplyCurrentProperties(CompositionBrush brush)
    {
        if (brush is CompositionColorBrush colorBrush)
        {
            colorBrush.Color = LuminosityColor;
        }
        else if (brush is CompositionEffectBrush)
        {
            brush.Properties.InsertColor("LuminosityColor.Color", LuminosityColor);
            TintOpacityToArithmeticCompositeEffectSourceAmount(TintOpacity, _acrylicTintOpacityMinThreshold,
                out var source1Amount, out var source2Amount);
            brush.Properties.InsertScalar("LuminosityBlender.Source1Amount", source1Amount);
            brush.Properties.InsertScalar("LuminosityBlender.Source2Amount", source2Amount);
        }
    }

    private void ReplaceResources(BrushResources next)
    {
        var previous = _resources;
        CompositionBrush = next?.Brush;
        _resources = next;
        previous?.Dispose();
    }

    private Task RebuildForSystemChangeAsync() => this.UpdatePresentationAsync(
        () => _connected && !_disposed, () => _ = BuildInternalAsync(++_generation));

    private async void OnEnergySaverStatusChanged(object sender, object e) => await RebuildForSystemChangeAsync();

    private async void OnAdvancedEffectsEnabledChanged(UISettings sender, object args) => await RebuildForSystemChangeAsync();

    private async Task<BrushResources> BuildHostBackdropAcrylicBrushInternalAsync(Compositor compositor, int generation)
    {
        var resources = new BrushResources();
        try
        {
            using var luminosityColorEffect = new ColorSourceEffect()
            {
                Name = "LuminosityColor",
                Color = LuminosityColor
            };

            TintOpacityToArithmeticCompositeEffectSourceAmount(TintOpacity, _acrylicTintOpacityMinThreshold,
                out var source1Amount,
                out var source2Amount);

            using var luminosityBlendingEffect = new ArithmeticCompositeEffect
            {
                Name = "LuminosityBlender",
                Source1 = new CompositionEffectSourceParameter("Backdrop"),
                Source2 = luminosityColorEffect,
                MultiplyAmount = 0,
                Source1Amount = source1Amount,
                Source2Amount = source2Amount,
                Offset = 0
            };

            using var noiseBorderEffect = new BorderEffect()
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
                Source = new CompositionEffectSourceParameter("Noise"),
            };

            using var noiseBlendingEffect = new BlendEffect()
            {
                Name = "NoiseBlender",
                Mode = BlendEffectMode.Overlay,
                Background = luminosityBlendingEffect,
                Foreground = noiseBorderEffect
            };

            Task propertyPause = null;
            AfterAcrylicPropertiesCaptured(true, ref propertyPause);
            if (propertyPause != null) await propertyPause;
            if (!IsCurrent(generation)) throw new OperationCanceledException();
            var noiseBrush = await LoadImageBrushAsync(NoiseTextureUri, compositor, resources, generation);

            IGraphicsEffect finalEffect;

            if (noiseBrush == null)
            {
                finalEffect = luminosityBlendingEffect;
            }
            else
            {
                finalEffect = noiseBlendingEffect;
            }

            using CompositionEffectFactory effectFactory = compositor.CreateEffectFactory(finalEffect,
                new[]
                {
                    "LuminosityColor.Color",
                    "LuminosityBlender.Source1Amount",
                    "LuminosityBlender.Source2Amount"
                });

            CompositionEffectBrush brush = resources.Own(effectFactory.CreateBrush());
            resources.Brush = brush;

            var hostBackdropBrush = resources.Own(compositor.CreateHostBackdropBrush());
            brush.SetSourceParameter("Backdrop", hostBackdropBrush);

            if (noiseBrush != null)
            {
                brush.SetSourceParameter("Noise", noiseBrush);
            }

            return resources;
        }
        catch (Exception error)
        {
            resources.Dispose();
            if (error is not OperationCanceledException) AnalyticsService.TrackEvent("FailedToBuildAcrylicBrushInternal");
            throw;
        }
    }

    private async Task<CompositionSurfaceBrush> LoadImageBrushAsync(Uri textureUri, Compositor compositor,
        BrushResources resources, int generation)
    {
        CompositionGraphicsDevice device = null;
        CompositionDrawingSurface surface = null;
        CompositionSurfaceBrush brush = null;
        try
        {
            var sharedDevice = CanvasDevice.GetSharedDevice();
            DisplayInformation display = DisplayInformation.GetForCurrentView();
            float dpi = display.LogicalDpi;

            using CanvasBitmap bitmap = await CanvasBitmap.LoadAsync(sharedDevice, textureUri, dpi >= 96 ? dpi : 96);
            if (!IsCurrent(generation)) throw new OperationCanceledException();

            device = CanvasComposition.CreateCompositionGraphicsDevice(compositor, sharedDevice);
            AfterNoiseResourceCreated(1);
            surface = device.CreateDrawingSurface(default, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
            AfterNoiseResourceCreated(2);

            Size size = bitmap.Size;
            Size sizeInPixels = new Size(bitmap.SizeInPixels.Width, bitmap.SizeInPixels.Height);
            CanvasComposition.Resize(surface, sizeInPixels);

            using (CanvasDrawingSession session = CanvasComposition.CreateDrawingSession(surface, new Rect(0, 0, sizeInPixels.Width, sizeInPixels.Height), dpi))
            {
                session.Clear(Color.FromArgb(0, 0, 0, 0));
                session.DrawImage(bitmap, new Rect(0, 0, size.Width, size.Height), new Rect(0, 0, size.Width, size.Height));
                session.EffectTileSize = new BitmapSize { Width = (uint)size.Width, Height = (uint)size.Height };
            }

            brush = compositor.CreateSurfaceBrush(surface);
            AfterNoiseResourceCreated(3);
            brush.Stretch = CompositionStretch.None;
            double pixels = display.RawPixelsPerViewPixel;
            if (pixels > 1)
            {
                brush.Scale = new Vector2((float)(1 / pixels));
                brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.NearestNeighbor;
            }
            resources.Own(device);
            resources.Own(surface);
            resources.Own(brush);
            var result = brush;
            device = null;
            surface = null;
            brush = null;
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            AnalyticsService.TrackEvent("FailedToLoadImageBrush");
            return null;
        }
        finally
        {
            // Partial image construction belongs to this operation until all
            // properties succeeded. A no-noise fallback retains none of it.
            DisposeNoiseResource(brush);
            DisposeNoiseResource(surface);
            DisposeNoiseResource(device);
        }
    }

    partial void AfterNoiseResourceCreated(int stage);
    partial void AfterNoiseResourceDisposed();

    private void DisposeNoiseResource(IDisposable resource)
    {
        if (resource == null) return;
        try { resource.Dispose(); AfterNoiseResourceDisposed(); }
        catch (Exception error) { LoggingService.LogException(error); }
    }

    private static void TintOpacityToArithmeticCompositeEffectSourceAmount(float tintOpacity, float minThreshold,
        out float source1Amount, out float source2Amount)
    {
        minThreshold = Math.Clamp(minThreshold, 0, 1);
        var adjustedTintOpacity = float.IsFinite(tintOpacity) ? Math.Clamp(tintOpacity, 0, 1) : 0.75f;
        adjustedTintOpacity = ((1 - minThreshold) * adjustedTintOpacity) + minThreshold;
        source1Amount = 1 - adjustedTintOpacity;
        source2Amount = adjustedTintOpacity;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RetireConnection();
        // A load/rebuild may still hold the semaphore. Its managed lifetime ends
        // with this brush, after all queued operations have released it.
    }

    private sealed partial class BrushResources : IDisposable
    {
        private readonly List<IDisposable> _owned = new();
        internal CompositionBrush Brush { get; set; }
        internal bool IsDisposed { get; private set; }
        internal T Own<T>(T resource) where T : IDisposable { _owned.Add(resource); return resource; }
        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            for (var index = _owned.Count - 1; index >= 0; index--)
            {
                try { _owned[index].Dispose(); }
                catch (Exception error) { LoggingService.LogException(error); }
            }
            _owned.Clear();
            Brush = null;
        }
    }
}
