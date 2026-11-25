using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using LanScreenStreaming.Core.Encoding;

namespace LanScreenStreaming.Core.Decoding;

/// <summary>
/// H.264 video decoder built on Media Foundation (the mirror of
/// <see cref="MediaFoundationEncoder"/>).
/// <para>
/// The received Annex-B H.264 bitstream is fed into the Media Foundation H.264
/// decoder MFT, the decoded NV12 output is converted back to BGRA with
/// <see cref="YuvConverter"/> and handed to the UI as a reusable
/// <see cref="DecodedFrame.RawData"/> buffer (stride = Width * 4).
/// </para>
/// </summary>
public sealed class MediaFoundationDecoder : IVideoDecoder
{
    private const int MfENeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfENotAccepting = unchecked((int)0xC00D36B5);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES: the MFT allocates its own output samples.
    private const int MfOutputStreamProvidesSamples = 0x00000100;

    // MF_LOW_LATENCY: tells the decoder to avoid frame reordering / lookahead.
    private static readonly Guid MfLowLatency = SinkWriterAttributeKeys.LowLatency;
    private static readonly Guid MfTransformAsync = TransformAttributeKeys.TransformAsync;
    private static readonly Guid MfTransformAsyncUnlock = TransformAttributeKeys.TransformAsyncUnlock;
    private static readonly Guid MftFriendlyName = TransformAttributeKeys.MftFriendlyNameAttribute;
    private static readonly Guid MftEnumHardwareUrl = TransformAttributeKeys.MftEnumHardwareUrlAttribute;

    private const uint EnumFlagsAll =
        (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagHardware |
               EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter);

    private readonly ILogger<MediaFoundationDecoder> _logger;

    private IMFActivateCollection? _activates;
    private IMFActivate? _activate;
    private IMFTransform? _transform;
    private OutputStreamInfo _outputInfo;
    private ID3D11Device? _d3dDevice;
    private IMFDXGIDeviceManager? _d3dManager;

    private byte[] _nv12Buffer = Array.Empty<byte>();
    private byte[] _bgraBuffer = Array.Empty<byte>();
    private int _width;
    private int _height;
    private int _framerate;
    private long _frameDuration;
    private long _frameNumber;
    private bool _mfStarted;
    private bool _initialized;

    public bool IsHardwareAccelerated { get; private set; }

    public string DecoderIdentity { get; private set; } = "Media Foundation H.264";

    public MediaFoundationDecoder(ILogger<MediaFoundationDecoder> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task InitializeAsync(int width, int height, int framerate, bool useHardware)
    {
        // NV12 requires even dimensions.
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _framerate = framerate <= 0 ? 30 : framerate;
        _frameDuration = 10_000_000L / _framerate;
        _frameNumber = 0;

        try
        {
            _logger.LogInformation(
                "Initializing H.264 decoder: {Width}x{Height} @ {Fps}fps, Hardware: {Hardware}",
                _width, _height, _framerate, useHardware);

            MediaFactory.MFStartup(false);
            _mfStarted = true;

            if (useHardware)
            {
                TryCreateD3DManager();
            }

            _activates = MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoDecoder,
                EnumFlagsAll,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 },
                null);

            _transform = CreateAndConfigureTransform(_activates, useHardware);
            if (_transform == null)
            {
                throw new InvalidOperationException("No usable H.264 decoder MFT was found on this system");
            }

            _nv12Buffer = new byte[YuvConverter.Nv12Size(_width, _height)];
            _initialized = true;

            _logger.LogInformation("H.264 decoder initialized. Hardware: {Hardware}", IsHardwareAccelerated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize H.264 decoder");
            throw;
        }

        return Task.CompletedTask;
    }

    private void TryCreateD3DManager()
    {
        try
        {
            _d3dDevice = D3D11.D3D11CreateDevice(
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 });

            _d3dManager = MediaFactory.MFCreateDXGIDeviceManager();
            _d3dManager.ResetDevice(_d3dDevice);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create a D3D11 device; hardware decoding will be unavailable");
            _d3dManager?.Dispose();
            _d3dManager = null;
            _d3dDevice?.Dispose();
            _d3dDevice = null;
        }
    }

    /// <summary>
    /// Tries hardware decoder MFTs first (when requested), then the software decoder.
    /// Asynchronous decoder MFTs are skipped: the viewer still needs a CPU BGRA
    /// buffer for WPF, and the async event pump is not worth the extra delay.
    /// </summary>
    private IMFTransform? CreateAndConfigureTransform(IMFActivateCollection activates, bool useHardware)
    {
        if (useHardware)
        {
            var hardware = ConfigureFirst(activates, wantHardware: true);
            if (hardware != null)
            {
                return hardware;
            }

            _logger.LogInformation("No usable hardware H.264 decoder; falling back to software");
        }

        return ConfigureFirst(activates, wantHardware: false);
    }

    private IMFTransform? ConfigureFirst(IMFActivateCollection activates, bool wantHardware)
    {
        foreach (var activate in activates)
        {
            if (IsHardwareTransform(activate) != wantHardware)
            {
                continue;
            }

            IMFTransform? transform = null;
            try
            {
                transform = activate.ActivateObject<IMFTransform>();

                if (UnlockAsyncTransform(transform))
                {
                    throw new InvalidOperationException("Skipping asynchronous decoder MFT");
                }

                try
                {
                    transform.Attributes.Set(MfLowLatency, 1u);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "MFT does not support MF_LOW_LATENCY");
                }

                if (wantHardware && _d3dManager != null)
                {
                    transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)_d3dManager.NativePointer);
                }

                using var inputType = CreateInputType();
                transform.SetInputType(0, inputType, 0);

                if (!TrySetOutputType(transform, 0))
                {
                    throw new InvalidOperationException("Decoder does not expose an NV12 output type");
                }

                transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);

                _activate = activate;
                IsHardwareAccelerated = wantHardware;
                DecoderIdentity = $"{ReadFriendlyName(activate)} ({(wantHardware ? "hardware" : "software")})";
                _logger.LogInformation("Selected H.264 decoder: {Identity}", DecoderIdentity);
                return transform;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Decoder MFT candidate rejected, trying next one");
                transform?.Dispose();
            }
        }

        return null;
    }

    private static bool IsHardwareTransform(IMFActivate activate)
    {
        try
        {
            return !string.IsNullOrEmpty(activate.GetString(MftEnumHardwareUrl));
        }
        catch
        {
            return false;
        }
    }

    private bool UnlockAsyncTransform(IMFTransform transform)
    {
        try
        {
            if (transform.Attributes.GetUInt32(MfTransformAsync) == 0)
            {
                return false;
            }

            transform.Attributes.Set(MfTransformAsyncUnlock, 1u);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query or unlock MF_TRANSFORM_ASYNC");
            return false;
        }
    }

    private static string ReadFriendlyName(IMFActivate activate)
    {
        try
        {
            return activate.GetString(MftFriendlyName) ?? "Media Foundation H.264 decoder";
        }
        catch
        {
            return "Media Foundation H.264 decoder";
        }
    }

    private IMFMediaType CreateInputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        type.Set(MediaTypeAttributeKeys.FrameSize, Pack(_width, _height));
        type.Set(MediaTypeAttributeKeys.FrameRate, Pack(_framerate, 1));
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1));
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // progressive
        return type;
    }

    /// <summary>
    /// Enumerates the decoder's available output types and applies the first NV12 one.
    /// </summary>
    private bool TrySetOutputType(IMFTransform transform, int streamId)
    {
        for (var index = 0; ; index++)
        {
            IMFMediaType? candidate = null;
            try
            {
                candidate = transform.GetOutputAvailableType(streamId, index);
            }
            catch
            {
                return false; // No more types available.
            }

            if (candidate == null)
            {
                return false;
            }

            using (candidate)
            {
                if (candidate.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12)
                {
                    continue;
                }

                try
                {
                    transform.SetOutputType(streamId, candidate, 0);
                    ReadOutputDimensions(candidate);

                    // Refresh the output stream characteristics for the applied type so
                    // DrainOutput knows whether it must supply the output sample.
                    _outputInfo = transform.GetOutputStreamInfo(streamId);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to apply NV12 decoder output type");
                    return false;
                }
            }
        }
    }

    private void ReadOutputDimensions(IMFMediaType outputType)
    {
        try
        {
            var frameSize = outputType.GetUInt64(MediaTypeAttributeKeys.FrameSize);
            var w = (int)(frameSize >> 32) & ~1;
            var h = (int)(frameSize & 0xFFFFFFFF) & ~1;
            if (w > 0 && h > 0)
            {
                _width = w;
                _height = h;
                _nv12Buffer = new byte[YuvConverter.Nv12Size(_width, _height)];
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read decoder output frame size, keeping configured size");
        }
    }

    private static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;

    public Task<DecodedFrame?> DecodeAsync(byte[] encodedData, CancellationToken cancellationToken = default)
    {
        if (!_initialized || _transform == null || encodedData.Length == 0)
        {
            return Task.FromResult<DecodedFrame?>(null);
        }

        try
        {
            var frameNumber = Interlocked.Increment(ref _frameNumber);
            var timestamp = frameNumber * _frameDuration;

            using (var buffer = MediaFactory.MFCreateMemoryBuffer(encodedData.Length))
            {
                buffer.Lock(out var destination, out _, out _);
                Marshal.Copy(encodedData, 0, destination, encodedData.Length);
                buffer.Unlock();
                buffer.CurrentLength = encodedData.Length;

                using var sample = MediaFactory.MFCreateSample();
                sample.AddBuffer(buffer);
                sample.SampleTime = timestamp;
                sample.SampleDuration = _frameDuration;

                ProcessInput(sample);
            }

            return Task.FromResult(DrainOutput(frameNumber));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to decode frame");
            return Task.FromResult<DecodedFrame?>(null);
        }
    }

    private void ProcessInput(IMFSample sample)
    {
        try
        {
            _transform!.ProcessInput(0, sample, 0);
        }
        catch (Exception ex) when (ex.HResult == MfENotAccepting)
        {
            // The transform still holds output from the previous frame; drain it and retry.
            DrainOutput(0);
            _transform!.ProcessInput(0, sample, 0);
        }
    }

    /// <summary>
    /// Drains every available decoded sample. Handles
    /// MF_E_TRANSFORM_STREAM_CHANGE (format renegotiation) on the first frame.
    /// </summary>
    private DecodedFrame? DrainOutput(long frameNumber)
    {
        DecodedFrame? last = null;

        // Some decoders allocate their own output samples; others require the caller
        // to provide one. Honor the stream flags to avoid E_INVALIDARG.
        var providesSamples = (_outputInfo.Flags & MfOutputStreamProvidesSamples) != 0;

        while (true)
        {
            var outputBuffer = new OutputDataBuffer { StreamID = 0 };
            IMFSample? providedSample = null;

            if (!providesSamples)
            {
                providedSample = MediaFactory.MFCreateSample();
                using var outputMemory = MediaFactory.MFCreateMemoryBuffer(Math.Max(_outputInfo.Size, 1));
                providedSample.AddBuffer(outputMemory);
                outputBuffer.Sample = providedSample;
            }

            SharpGen.Runtime.Result result;
            try
            {
                result = _transform!.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);
            }
            catch
            {
                providedSample?.Dispose();
                throw;
            }

            if (result.Code == MfENeedMoreInput)
            {
                providedSample?.Dispose();
                break;
            }

            if (result.Code == MfETransformStreamChange)
            {
                providedSample?.Dispose();
                if (!RenegotiateOutputType())
                {
                    _logger.LogWarning("Decoder signalled a stream change but no NV12 output type could be applied");
                    break;
                }

                // The output type (and therefore the output stream info) may have changed.
                providesSamples = (_outputInfo.Flags & MfOutputStreamProvidesSamples) != 0;
                continue;
            }

            if (result.Failure)
            {
                _logger.LogWarning("Decoder ProcessOutput failed with 0x{Code:X8}", result.Code);
                providedSample?.Dispose();
                break;
            }

            var sample = outputBuffer.Sample;
            if (sample == null)
            {
                providedSample?.Dispose();
                continue;
            }

            try
            {
                last = ConvertSample(sample, frameNumber) ?? last;
            }
            finally
            {
                // Disposes either the MFT-provided sample or the one we created.
                sample.Dispose();
            }
        }

        return last;
    }

    private bool RenegotiateOutputType()
    {
        var transform = _transform;
        if (transform == null)
        {
            return false;
        }

        return TrySetOutputType(transform, 0);
    }

    private DecodedFrame? ConvertSample(IMFSample sample, long frameNumber)
    {
        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out var source, out _, out var length);
        try
        {
            if (length <= 0)
            {
                return null;
            }

            var expected = YuvConverter.Nv12Size(_width, _height);
            if (_nv12Buffer.Length < expected)
            {
                _nv12Buffer = new byte[expected];
            }

            // The contiguous buffer is exactly NV12 (Y plane + interleaved UV).
            var copyLength = Math.Min(length, expected);
            Marshal.Copy(source, _nv12Buffer, 0, copyLength);

            // Reuse the BGRA output buffer: allocating a multi-megabyte array per
            // frame puts constant pressure on the Large Object Heap and causes the
            // GC pauses that show up as dropped frames and latency spikes.
            var bgraSize = _width * _height * 4;
            if (_bgraBuffer.Length != bgraSize)
            {
                _bgraBuffer = new byte[bgraSize];
            }

            YuvConverter.Nv12ToBgra(_nv12Buffer, _width, _height, _bgraBuffer);

            return new DecodedFrame
            {
                RawData = _bgraBuffer,
                Bitmap = null,
                Width = _width,
                Height = _height,
                DecodeTimestamp = DateTime.UtcNow.Ticks,
                FrameNumber = frameNumber
            };
        }
        finally
        {
            contiguous.Unlock();
        }
    }

    public void Dispose()
    {
        try
        {
            try
            {
                _transform?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignoring error while signalling end of stream to decoder");
            }

            _transform?.Dispose();
            _transform = null;

            _activate?.Dispose();
            _activate = null;

            _activates?.Dispose();
            _activates = null;

            _d3dManager?.Dispose();
            _d3dManager = null;
            _d3dDevice?.Dispose();
            _d3dDevice = null;

            if (_mfStarted)
            {
                MediaFactory.MFShutdown();
                _mfStarted = false;
            }

            _initialized = false;
            _logger.LogInformation("H.264 decoder disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing H.264 decoder");
        }
    }
}
