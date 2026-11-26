using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using LanScreenStreaming.Core.Capture;

namespace LanScreenStreaming.Core.Encoding;

/// <summary>
/// H.264 video encoder built on Media Foundation.
/// <para>
/// The captured BGRA frame is converted to NV12 (see <see cref="YuvConverter"/>),
/// fed into the Media Foundation H.264 encoder MFT and the resulting Annex-B
/// bitstream is returned. Compared to sending raw GZip-compressed frames this
/// reduces the network payload by roughly 10-50x, which is what keeps latency low
/// on a LAN.
/// </para>
/// <para>
/// Hardware encoders (Intel Quick Sync Video, NVIDIA NVENC, AMD VCE) are exposed as
/// <b>asynchronous</b> MFTs: after unlocking them they must be driven through the
/// <see cref="IMFMediaEventGenerator"/> event model instead of the synchronous
/// <c>ProcessInput</c>/<c>ProcessOutput</c> polling loop, and they require a D3D11
/// device manager to be handed to them before their media types are set. Getting
/// any of this wrong silently keeps the encoder on the CPU at a fraction of the
/// achievable frame rate, so this class supports both the synchronous (software)
/// and asynchronous (hardware) paths.
/// </para>
/// </summary>
public sealed class MediaFoundationEncoder : IVideoEncoder
{
    private const int MfENeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfENotAccepting = unchecked((int)0xC00D36B5);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private const int MfENoEventsAvailable = unchecked((int)0xC00D3E80);

    // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES: the MFT allocates its own output samples.
    private const int MfOutputStreamProvidesSamples = 0x00000100;

    // MF_EVENT_FLAG_NO_WAIT: return immediately (MF_E_NO_EVENTS_AVAILABLE) if no event is pending.
    private const int MfEventFlagNoWait = 0x00000001;

    // MFSampleExtension_CleanPoint / "sample is a keyframe" flag.
    private const int MfSampleFlagCleanPoint = 0x00000001;

    // Attribute GUIDs are taken straight from the Vortice bindings so they always
    // match the real Media Foundation values. Hand-written GUIDs were subtly wrong
    // and silently kept hardware encoders locked (see Codebase Audit.md §7.1).
    private static readonly Guid MfLowLatency = SinkWriterAttributeKeys.LowLatency;
    private static readonly Guid MfTransformAsync = TransformAttributeKeys.TransformAsync;
    private static readonly Guid MfTransformAsyncUnlock = TransformAttributeKeys.TransformAsyncUnlock;
    private static readonly Guid MftFriendlyName = TransformAttributeKeys.MftFriendlyNameAttribute;
    private static readonly Guid MftEnumHardwareUrl = TransformAttributeKeys.MftEnumHardwareUrlAttribute;

    // ICodecAPI::SetValue(&CODECAPI_AVEncVideoForceKeyFrame, VT_UI4(1)) forces hardware
    // and async MFTs (e.g. Intel Quick Sync) to emit an IDR on the very next frame.
    private static readonly Guid CodecApiIid = new("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA");
    private static readonly Guid CodecApiForceKeyFrame = new("398C1B98-8353-475A-9EF2-8F265D260345");

    // MFTEnumEx flags: include hardware and asynchronous MFTs (previously excluded by
    // MFT_ENUM_FLAG_SYNCMFT, which is why hardware acceleration never activated —
    // Codebase Audit.md §7.1), and let Media Foundation sort candidates by merit.
    // MFT_ENUM_FLAG_TRANSCODE_ONLY is intentionally omitted: those MFTs are not
    // suitable for a real-time pipeline.
    private const uint EnumFlagsAll =
        (uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagHardware |
               EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter);

    // Upper bound for an asynchronous MFT to hand back an encoded sample for one
    // input frame. Kept small so a stall degrades to a dropped frame rather than a
    // frozen pipeline.
    private const int AsyncPumpTimeoutMs = 200;

    private readonly ILogger<MediaFoundationEncoder> _logger;

    private IMFActivateCollection? _activates;
    private IMFActivate? _activate;
    private IMFTransform? _transform;
    private IMFMediaEventGenerator? _eventGenerator;
    private OutputStreamInfo _outputInfo;

    private ID3D11Device? _d3dDevice;
    private IMFDXGIDeviceManager? _d3dManager;

    private byte[] _sequenceHeader = Array.Empty<byte>();
    private byte[] _bgraBuffer = Array.Empty<byte>();
    private byte[] _nv12Buffer = Array.Empty<byte>();

    private int _width;
    private int _height;
    private int _framerate;
    private long _bitrate;
    private long _frameDuration;
    private long _frameNumber;
    private bool _mfStarted;
    private bool _initialized;
    private bool _isAsync;

    // Set by RequestKeyframe() from another thread; consumed by the encode loop.
    private int _forceKeyframeRequested;
    private int _framesSinceKeyframe;

    // Emit a keyframe at least this often (safety net for clients that join a
    // stream without a preceding request, plus general stream integrity).
    private int _keyframeIntervalFrames;

    public bool IsHardwareAccelerated { get; private set; }

    /// <inheritdoc />
    public string EncoderIdentity { get; private set; } = "Media Foundation H.264";

    public MediaFoundationEncoder(ILogger<MediaFoundationEncoder> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task InitializeAsync(int width, int height, int framerate, long bitrate, bool useHardware)
    {
        // NV12 requires even dimensions.
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _framerate = framerate <= 0 ? 30 : framerate;
        _bitrate = bitrate <= 0 ? 5_000_000 : bitrate;
        _frameDuration = 10_000_000L / _framerate;
        _frameNumber = 0;
        _framesSinceKeyframe = 0;
        _forceKeyframeRequested = 0;

        // One keyframe every second so a late joiner or a loss recovery stays short.
        _keyframeIntervalFrames = Math.Max(1, _framerate);

        try
        {
            _logger.LogInformation(
                "Initializing H.264 encoder: {Width}x{Height} @ {Fps}fps, {Bitrate}bps",
                _width, _height, _framerate, _bitrate);

            MediaFactory.MFStartup(false);
            _mfStarted = true;

            if (useHardware)
            {
                // Hardware encoders consume frames through a D3D11 device manager.
                TryCreateD3DManager();
            }

            _activates = MediaFactory.MFTEnumEx(
                TransformCategoryGuids.VideoEncoder,
                EnumFlagsAll,
                new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 },
                null);

            _transform = CreateAndConfigureTransform(_activates, useHardware);
            if (_transform == null)
            {
                throw new InvalidOperationException("No usable H.264 encoder MFT was found on this system");
            }

            _nv12Buffer = new byte[YuvConverter.Nv12Size(_width, _height)];
            _initialized = true;

            _logger.LogInformation("H.264 encoder initialized. Hardware: {Hardware}, SequenceHeader: {HeaderBytes} bytes",
                IsHardwareAccelerated, _sequenceHeader.Length);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize H.264 encoder");
            throw;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates a hardware D3D11 device and wraps it in a DXGI device manager so it
    /// can be handed to a hardware encoder MFT. Failure is non-fatal: hardware
    /// encoders then simply fail to configure and the software encoder is used.
    /// </summary>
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

            _logger.LogInformation("D3D11 device created for hardware video encoding");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not create a D3D11 device; hardware encoding will be unavailable");

            _d3dManager?.Dispose();
            _d3dManager = null;
            _d3dDevice?.Dispose();
            _d3dDevice = null;
        }
    }

    /// <summary>
    /// Selects and configures an H.264 encoder MFT. When hardware acceleration is
    /// requested the hardware candidates are tried first and, if none is usable,
    /// the software encoder is used as a fallback (Section 4.4; P1-08).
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

            _logger.LogInformation(
                "No usable hardware H.264 encoder was found; falling back to the software encoder");
        }

        var software = ConfigureFirst(activates, wantHardware: false);
        if (software != null)
        {
            return software;
        }

        _logger.LogWarning(
            "No usable {Kind} H.264 encoder MFT was found on this system",
            useHardware ? "hardware or software" : "software");
        return null;
    }

    /// <summary>
    /// Tries every enumerated encoder MFT that matches the requested kind (hardware
    /// or software) and returns the first one that configures — and, for hardware or
    /// asynchronous MFTs, that also emits output — successfully.
    /// </summary>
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

                var isAsync = UnlockAsyncTransform(transform);

                // Request the lowest possible latency (no reordering / lookahead).
                try
                {
                    transform.Attributes.Set(MfLowLatency, 1u);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "MFT does not support MF_LOW_LATENCY");
                }

                // CODECAPI_AVEncMPVDefaultBPictureCount = 0: never emit B-frames.
                try
                {
                    transform.Attributes.Set(new Guid("8D390AAC-DC5C-4200-B57F-814D04BABAB2"), 0u);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Encoder MFT does not accept a B-frame count of 0");
                }

                // Hardware encoders require the D3D11 device manager before their
                // media types are negotiated.
                if (wantHardware && _d3dManager != null)
                {
                    transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)_d3dManager.NativePointer);
                }

                // For a video encoder the output (compressed) type must be set first.
                using var outputType = CreateOutputType();
                transform.SetOutputType(0, outputType, 0);
                var sequenceHeader = ReadSequenceHeader(outputType);

                using var inputType = CreateInputType();
                transform.SetInputType(0, inputType, 0);

                var outputInfo = transform.GetOutputStreamInfo(0);

                transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
                transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

                // Publish the candidate state so the async pump can drive the MFT
                // during the initialization probe.
                _transform = transform;
                _outputInfo = outputInfo;
                _sequenceHeader = sequenceHeader;
                _isAsync = isAsync;
                _eventGenerator = isAsync ? transform.QueryInterface<IMFMediaEventGenerator>() : null;

                // A hardware or asynchronous MFT can accept the media types and still
                // never emit a sample (e.g. the driver is unavailable). Verify it by
                // pushing one synthetic frame; if nothing comes out, reject it so the
                // caller falls back to a working encoder instead of stalling silently.
                if ((wantHardware || isAsync) && !ProbeTransform())
                {
                    throw new InvalidOperationException(
                        "Encoder MFT produced no output during the initialization probe");
                }

                _activate = activate;
                IsHardwareAccelerated = wantHardware;
                EncoderIdentity = BuildEncoderIdentity(activate, wantHardware, isAsync);

                // The probe consumed the encoder's first (IDR) frame, so ask for an IDR
                // on the first real frame to let a viewer start decoding immediately.
                if (wantHardware || isAsync)
                {
                    Interlocked.Exchange(ref _forceKeyframeRequested, 1);
                }

                _logger.LogInformation(
                    "Selected H.264 encoder: {Identity} (hardware: {Hardware}, async: {Async})",
                    EncoderIdentity, wantHardware, isAsync);
                return transform;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Rejected {Kind} encoder MFT candidate",
                    wantHardware ? "hardware" : "software");

                // Drop the half-configured candidate state before moving on.
                _eventGenerator?.Dispose();
                _eventGenerator = null;
                _transform = null;
                _isAsync = false;
                transform?.Dispose();
            }
        }

        return null;
    }

    /// <summary>
    /// Reports whether the given activation object represents a hardware MFT, using
    /// the presence of <c>MFT_ENUM_HARDWARE_URL_Attribute</c> as the marker.
    /// </summary>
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

    /// <summary>
    /// Returns whether the transform is asynchronous and, when it is, unlocks it so
    /// its media types can be set programmatically (required by Media Foundation).
    /// </summary>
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

    private static string BuildEncoderIdentity(IMFActivate activate, bool isHardware, bool isAsync)
    {
        string? friendlyName = null;
        try
        {
            friendlyName = activate.GetString(MftFriendlyName);
        }
        catch
        {
            // The friendly name is optional.
        }

        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            friendlyName = "Media Foundation H.264";
        }

        var mode = isHardware ? "hardware" : (isAsync ? "async software" : "software");
        return $"{friendlyName} ({mode})";
    }

    /// <summary>
    /// Pushes a single synthetic frame through the transform and reports whether it
    /// produced any output. Used to accept or reject a hardware/asynchronous encoder
    /// during initialization.
    /// </summary>
    private bool ProbeTransform()
    {
        if (_transform == null)
        {
            return false;
        }

        var probe = new byte[YuvConverter.Nv12Size(_width, _height)];
        using var buffer = MediaFactory.MFCreateMemoryBuffer(probe.Length);
        buffer.Lock(out var destination, out _, out _);
        Marshal.Copy(probe, 0, destination, probe.Length);
        buffer.Unlock();
        buffer.CurrentLength = probe.Length;

        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = 0;
        sample.SampleDuration = _frameDuration;

        if (_isAsync)
        {
            var (data, _) = PumpAsync(sample);
            return data.Length > 0;
        }

        _transform.ProcessInput(0, sample, 0);

        // A synchronous MFT emits within the first drain.
        for (var i = 0; i < 2; i++)
        {
            var (data, _) = DrainOutput(_transform, _outputInfo, _sequenceHeader);
            if (data.Length > 0)
            {
                return true;
            }

            if (i + 1 < 2)
            {
                Thread.Sleep(1);
            }
        }

        return false;
    }

    private IMFMediaType CreateOutputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
        type.Set(MediaTypeAttributeKeys.FrameSize, Pack(_width, _height));
        type.Set(MediaTypeAttributeKeys.FrameRate, Pack(_framerate, 1));
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1));
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // progressive
        type.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)_bitrate);
        type.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)Math.Max(1, _framerate)); // ~1s GOP
        // Baseline has no B-frames, which is the lowest-latency H.264 profile a
        // weak viewer can decode without extra reorder delay.
        try
        {
            type.Set(MediaTypeAttributeKeys.Mpeg2Profile, 66u); // eAVEncH264VProfile_Base
        }
        catch
        {
            // Some hardware MFTs reject an explicit profile; they still get low-latency.
        }
        return type;
    }

    private IMFMediaType CreateInputType()
    {
        var type = MediaFactory.MFCreateMediaType();
        type.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        type.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        type.Set(MediaTypeAttributeKeys.FrameSize, Pack(_width, _height));
        type.Set(MediaTypeAttributeKeys.FrameRate, Pack(_framerate, 1));
        type.Set(MediaTypeAttributeKeys.PixelAspectRatio, Pack(1, 1));
        type.Set(MediaTypeAttributeKeys.InterlaceMode, 2u); // progressive
        type.Set(MediaTypeAttributeKeys.FixedSizeSamples, true);
        type.Set(MediaTypeAttributeKeys.SampleSize, (uint)YuvConverter.Nv12Size(_width, _height));
        type.Set(MediaTypeAttributeKeys.DefaultStride, (uint)_width);
        return type;
    }

    private static byte[] ReadSequenceHeader(IMFMediaType outputType)
    {
        try
        {
            return outputType.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader) ?? Array.Empty<byte>();
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static ulong Pack(int high, int low) => ((ulong)(uint)high << 32) | (uint)low;

    public Task<EncodedFrame?> EncodeAsync(CapturedFrame frame, CancellationToken cancellationToken = default)
    {
        if (!_initialized || _transform == null)
        {
            return Task.FromResult<EncodedFrame?>(null);
        }

        try
        {
            if (frame.Bitmap is not Bitmap bitmap)
            {
                _logger.LogWarning("Frame bitmap is missing or of an unexpected type");
                return Task.FromResult<EncodedFrame?>(null);
            }

            var srcWidth = frame.Width > 0 ? frame.Width : _width;
            var srcHeight = frame.Height > 0 ? frame.Height : _height;

            // Copy the locked pixels into a contiguous, reusable BGRA buffer.
            var bits = bitmap.LockBits(
                new Rectangle(0, 0, srcWidth, srcHeight),
                ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                var stride = bits.Stride;
                var required = stride * srcHeight;
                if (_bgraBuffer.Length < required)
                {
                    _bgraBuffer = new byte[required];
                }

                if (stride == srcWidth * 4)
                {
                    Marshal.Copy(bits.Scan0, _bgraBuffer, 0, required);
                }
                else
                {
                    for (var y = 0; y < srcHeight; y++)
                    {
                        Marshal.Copy(bits.Scan0 + y * stride, _bgraBuffer, y * stride, stride);
                    }
                }

                YuvConverter.BgraToNv12(_bgraBuffer, srcWidth, srcHeight, stride, _nv12Buffer, _width, _height);
            }
            finally
            {
                bitmap.UnlockBits(bits);
            }

            var frameNumber = Interlocked.Increment(ref _frameNumber);
            var timestamp = frameNumber * _frameDuration;

            // Force a keyframe when one was requested (e.g. a new client joined)
            // and periodically otherwise. The encoder does not honor
            // MF_MT_MAX_KEYFRAME_SPACING reliably, so without this a client that
            // joins mid-stream would never receive an IDR it can decode.
            var forceRequested = Interlocked.Exchange(ref _forceKeyframeRequested, 0) != 0;
            if (forceRequested || ++_framesSinceKeyframe >= _keyframeIntervalFrames)
            {
                RestartSequence();
            }

            byte[] data;
            bool isKeyframe;

            using (var buffer = MediaFactory.MFCreateMemoryBuffer(_nv12Buffer.Length))
            {
                buffer.Lock(out var destination, out _, out _);
                Marshal.Copy(_nv12Buffer, 0, destination, _nv12Buffer.Length);
                buffer.Unlock();
                buffer.CurrentLength = _nv12Buffer.Length;

                using var sample = MediaFactory.MFCreateSample();
                sample.AddBuffer(buffer);
                sample.SampleTime = timestamp;
                sample.SampleDuration = _frameDuration;

                if (_isAsync)
                {
                    (data, isKeyframe) = PumpAsync(sample);
                }
                else
                {
                    ProcessInput(_transform, sample);
                    (data, isKeyframe) = DrainOutput(_transform, _outputInfo, _sequenceHeader);
                }
            }

            if (data.Length == 0)
            {
                return Task.FromResult<EncodedFrame?>(null);
            }

            var encoded = new EncodedFrame
            {
                Data = data,
                IsKeyframe = isKeyframe || frameNumber == 1,
                Timestamp = frame.CaptureTimestamp,
                FrameNumber = frameNumber
            };

            _logger.LogTrace("Encoded frame {FrameNumber}: {Size} bytes, keyframe: {IsKeyframe}",
                encoded.FrameNumber, encoded.Size, encoded.IsKeyframe);

            return Task.FromResult<EncodedFrame?>(encoded);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to encode frame");
            return Task.FromResult<EncodedFrame?>(null);
        }
    }

    private void ProcessInput(IMFTransform transform, IMFSample sample)
    {
        try
        {
            transform.ProcessInput(0, sample, 0);
        }
        catch (Exception ex) when (ex.HResult == MfENotAccepting)
        {
            // The transform still holds output from the previous frame; drain it and retry.
            DrainOutput(transform, _outputInfo, _sequenceHeader);
            transform.ProcessInput(0, sample, 0);
        }
    }

    /// <summary>
    /// Drives an asynchronous MFT through its event model: feeds the sample when the
    /// transform signals <c>METransformNeedInput</c> and collects the encoded sample
    /// on <c>METransformHaveOutput</c>. Returns as soon as the first non-empty output
    /// sample is produced, or an empty result if the bounded wait elapses.
    /// </summary>
    private (byte[] Data, bool IsKeyframe) PumpAsync(IMFSample sample)
    {
        using var output = new MemoryStream();
        var isKeyframe = false;
        var inputSent = false;
        var deadline = DateTime.UtcNow.AddMilliseconds(AsyncPumpTimeoutMs);

        while (output.Length == 0 && DateTime.UtcNow < deadline)
        {
            IMFMediaEvent? evt;
            try
            {
                evt = _eventGenerator!.GetEvent(MfEventFlagNoWait);
            }
            catch (Exception ex) when (ex.HResult == MfENoEventsAvailable)
            {
                // No event queued yet. Yield the current time slice instead of
                // Thread.Sleep(1): on Windows a 1 ms sleep actually blocks for a
                // full timer tick (~15 ms) unless timer resolution was raised, and
                // that wait dominated the per-frame cost of the hardware path.
                Thread.Yield();
                continue;
            }

            using (evt)
            {
                var type = (MediaEventTypes)evt.EventType;
                if (type == MediaEventTypes.TransformNeedInput)
                {
                    if (!inputSent)
                    {
                        _transform!.ProcessInput(0, sample, 0);
                        inputSent = true;
                    }
                }
                else if (type == MediaEventTypes.TransformHaveOutput)
                {
                    var (chunk, key) = DrainOneOutput();
                    if (chunk.Length > 0)
                    {
                        output.Write(chunk, 0, chunk.Length);
                        isKeyframe |= key;
                    }
                }
            }
        }

        var body = output.ToArray();

        // Detecting the keyframe from the "clean point" sample flag alone is
        // unreliable: several encoder MFTs never set it. The bitstream itself is
        // authoritative, so look for an IDR slice NAL unit (type 5).
        if (!isKeyframe && body.Length > 0)
        {
            isKeyframe = ContainsIdrSlice(body);
        }

        if (isKeyframe && _sequenceHeader.Length > 0)
        {
            var combined = new byte[_sequenceHeader.Length + body.Length];
            Buffer.BlockCopy(_sequenceHeader, 0, combined, 0, _sequenceHeader.Length);
            Buffer.BlockCopy(body, 0, combined, _sequenceHeader.Length, body.Length);
            return (combined, true);
        }

        return (body, isKeyframe);
    }

    /// <summary>
    /// Performs a single <c>ProcessOutput</c> call on an asynchronous MFT, handling
    /// <c>MF_E_TRANSFORM_STREAM_CHANGE</c> (the encoder asking for the output type to
    /// be renegotiated before it produces its first sample) transparently.
    /// </summary>
    private (byte[] Data, bool IsKeyframe) DrainOneOutput()
    {
        var providesSamples = (_outputInfo.Flags & MfOutputStreamProvidesSamples) != 0;
        var outputBuffer = new OutputDataBuffer { StreamID = 0 };
        IMFSample? providedSample = null;

        if (!providesSamples)
        {
            providedSample = MediaFactory.MFCreateSample();
            var memory = MediaFactory.MFCreateMemoryBuffer(Math.Max(_outputInfo.Size, 1));
            providedSample.AddBuffer(memory);
            outputBuffer.Sample = providedSample;
        }

        Result result;
        try
        {
            result = _transform!.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);
        }
        catch
        {
            providedSample?.Dispose();
            throw;
        }

        if (result.Code == MfETransformStreamChange)
        {
            providedSample?.Dispose();
            RenegotiateOutputType();
            return (Array.Empty<byte>(), false);
        }

        if (result.Code == MfENeedMoreInput || result.Failure)
        {
            providedSample?.Dispose();
            return (Array.Empty<byte>(), false);
        }

        var sample = outputBuffer.Sample;
        if (sample == null)
        {
            providedSample?.Dispose();
            return (Array.Empty<byte>(), false);
        }

        try
        {
            var isKeyframe = (sample.SampleFlags & MfSampleFlagCleanPoint) != 0;

            using var contiguous = sample.ConvertToContiguousBuffer();
            contiguous.Lock(out var source, out _, out var length);
            try
            {
                if (length <= 0)
                {
                    return (Array.Empty<byte>(), isKeyframe);
                }

                var chunk = new byte[length];
                Marshal.Copy(source, chunk, 0, length);
                return (chunk, isKeyframe);
            }
            finally
            {
                contiguous.Unlock();
            }
        }
        finally
        {
            // Disposes either the MFT-provided sample or the one we created.
            sample.Dispose();
        }
    }

    /// <summary>
    /// Re-applies the encoder output type from the currently available types. Called
    /// when an asynchronous MFT signals <c>MF_E_TRANSFORM_STREAM_CHANGE</c>, which it
    /// does before producing its first sample.
    /// </summary>
    private void RenegotiateOutputType()
    {
        using var newType = _transform!.GetOutputAvailableType(0, 0);
        _transform.SetOutputType(0, newType, 0);

        var header = ReadSequenceHeader(newType);
        if (header.Length > 0)
        {
            _sequenceHeader = header;
        }

        _outputInfo = _transform.GetOutputStreamInfo(0);
    }

    /// <summary>
    /// Updates sample duration and IDR cadence after a live FPS downshift.
    /// </summary>
    public void SetTargetFps(int framerate)
    {
        var fps = framerate <= 0 ? 15 : framerate;
        _framerate = fps;
        _frameDuration = 10_000_000L / fps;
        _keyframeIntervalFrames = Math.Max(1, fps);
    }

    /// <summary>
    /// Asks the encoder to emit a keyframe (IDR) for the next frame, so a client
    /// that just joined can start decoding immediately. Safe to call from any thread.
    /// </summary>
    public void RequestKeyframe()
    {
        Interlocked.Exchange(ref _forceKeyframeRequested, 1);
    }

    /// <summary>
    /// Forces the encoder to emit an IDR keyframe on the next input frame.
    /// Uses <c>ICodecAPI</c> (<c>CODECAPI_AVEncVideoForceKeyFrame</c>) first so
    /// hardware/async MFTs (such as Intel Quick Sync) produce an IDR immediately,
    /// falling back to re-applying the output type if <c>ICodecAPI</c> is unavailable.
    /// </summary>
    private void RestartSequence()
    {
        if (_transform == null)
        {
            return;
        }

        if (TryForceCodecApiKeyframe())
        {
            _framesSinceKeyframe = 0;
            return;
        }

        // ICodecAPI is unavailable on this MFT: renegotiating the output type is
        // the fallback. It works but is heavier, so keep it visible in logs —
        // if this fires every GOP the CodecAPI path needs investigation (audit M6).
        _logger.LogDebug("Forcing keyframe via output-type renegotiation (ICodecAPI unavailable)");

        try
        {
            using var outputType = CreateOutputType();
            _transform.SetOutputType(0, outputType, 0);
            _framesSinceKeyframe = 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not restart encoder sequence");
        }
    }

    private bool TryForceCodecApiKeyframe()
    {
        if (_transform == null)
        {
            return false;
        }

        var iid = CodecApiIid;
        if (Marshal.QueryInterface(_transform.NativePointer, in iid, out var codecApiPtr) != 0 ||
            codecApiPtr == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var codecApi = (ICodecApi)Marshal.GetObjectForIUnknown(codecApiPtr);
            try
            {
                var api = CodecApiForceKeyFrame;
                var value = new VariantUInt32 { vt = 19 /* VT_UI4 */, ulVal = 1 };
                var hr = codecApi.SetValue(ref api, ref value);
                if (hr >= 0)
                {
                    _logger.LogDebug("Forced IDR keyframe via ICodecAPI");
                    return true;
                }

                _logger.LogDebug("ICodecAPI::SetValue(AVEncVideoForceKeyFrame) returned 0x{Hr:X8}", hr);
                return false;
            }
            finally
            {
                Marshal.ReleaseComObject(codecApi);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ICodecAPI force-keyframe failed");
            return false;
        }
        finally
        {
            Marshal.Release(codecApiPtr);
        }
    }

    [ComImport]
    [Guid("901DB4C7-31CE-41A2-85DC-8FA0BF41B8DA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecApi
    {
        [PreserveSig] int IsSupported(ref Guid api);
        [PreserveSig] int IsModifiable(ref Guid api);
        [PreserveSig] int GetParameterRange(ref Guid api, out IntPtr valueMin, out IntPtr valueMax, out IntPtr steppingDelta);
        [PreserveSig] int GetParameterValues(ref Guid api, out IntPtr values, out uint valuesCount);
        [PreserveSig] int GetDefaultValue(ref Guid api, out VariantUInt32 value);
        [PreserveSig] int GetValue(ref Guid api, out VariantUInt32 value);
        [PreserveSig] int SetValue(ref Guid api, ref VariantUInt32 value);
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VariantUInt32
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint ulVal;
    }

    /// <summary>
    /// Drains every available output sample (synchronous MFT path), concatenating the
    /// produced NAL units. The SPS/PPS header is prepended to keyframes so a client
    /// can (re)join the stream at any time.
    /// </summary>
    private (byte[] Data, bool IsKeyframe) DrainOutput(
        IMFTransform transform, in OutputStreamInfo outputInfo, byte[] sequenceHeader)
    {
        using var output = new MemoryStream();
        var isKeyframe = false;

        // The inbox H.264 encoder does NOT allocate its own output samples; in that
        // case we must create one (sized from GetOutputStreamInfo) before each call.
        var providesSamples = (outputInfo.Flags & MfOutputStreamProvidesSamples) != 0;

        while (true)
        {
            var outputBuffer = new OutputDataBuffer { StreamID = 0 };
            IMFSample? providedSample = null;

            if (!providesSamples)
            {
                providedSample = MediaFactory.MFCreateSample();
                using var outputMemory = MediaFactory.MFCreateMemoryBuffer(Math.Max(outputInfo.Size, 1));
                providedSample.AddBuffer(outputMemory);
                outputBuffer.Sample = providedSample;
            }

            SharpGen.Runtime.Result result;
            try
            {
                result = transform.ProcessOutput(ProcessOutputFlags.None, 1, ref outputBuffer, out _);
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

            if (result.Failure)
            {
                _logger.LogWarning("ProcessOutput failed with 0x{Code:X8}", result.Code);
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
                if ((sample.SampleFlags & MfSampleFlagCleanPoint) != 0)
                {
                    isKeyframe = true;
                }

                using var contiguous = sample.ConvertToContiguousBuffer();
                contiguous.Lock(out var source, out _, out var length);
                try
                {
                    if (length > 0)
                    {
                        var chunk = new byte[length];
                        Marshal.Copy(source, chunk, 0, length);
                        output.Write(chunk, 0, length);
                    }
                }
                finally
                {
                    contiguous.Unlock();
                }
            }
            finally
            {
                // Disposes either the MFT-provided sample or the one we created.
                sample.Dispose();
            }
        }

        var body = output.ToArray();

        // Detecting the keyframe from the "clean point" sample flag alone is
        // unreliable: several encoder MFTs never set it. The bitstream itself is
        // authoritative, so look for an IDR slice NAL unit (type 5).
        if (!isKeyframe && body.Length > 0)
        {
            isKeyframe = ContainsIdrSlice(body);
        }

        if (isKeyframe && sequenceHeader.Length > 0)
        {
            var combined = new byte[sequenceHeader.Length + body.Length];
            Buffer.BlockCopy(sequenceHeader, 0, combined, 0, sequenceHeader.Length);
            Buffer.BlockCopy(body, 0, combined, sequenceHeader.Length, body.Length);
            return (combined, true);
        }

        return (body, isKeyframe);
    }

    /// <summary>
    /// Returns true when the Annex-B bitstream contains an IDR slice NAL unit
    /// (nal_unit_type 5), which marks a keyframe.
    /// </summary>
    private static bool ContainsIdrSlice(byte[] data)
    {
        // Walk the Annex-B start codes (00 00 01); the byte after a start code
        // holds the NAL unit type in its low five bits. This also matches the
        // 4-byte form (00 00 00 01) starting one byte later.
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if ((data[i + 3] & 0x1F) == 5)
                {
                    return true;
                }

                i += 2;
            }
        }

        return false;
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
                _logger.LogDebug(ex, "Ignoring error while signalling end of stream to encoder");
            }

            _eventGenerator?.Dispose();
            _eventGenerator = null;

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
            _logger.LogInformation("H.264 encoder disposed");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error disposing H.264 encoder");
        }
    }
}
