using System.Runtime.InteropServices;
using MindStudio.Engine;
using NAudio.MediaFoundation;

namespace MindStudio.App;

/// <summary>
/// Windows' own AAC decoder (Media Foundation), fed one ADTS frame at a time and giving 16-bit PCM back.
/// It handles AAC-LC and HE-AAC v1/v2 ("AAC+"), which decodes at twice the rate its header says; the real
/// output rate and channels are read back from the decoder. ("N" editions of Windows need the Media Feature Pack.)
/// Use from one thread at a time.
/// </summary>
internal sealed class AacDecoder : IDisposable
{
    private static readonly Guid AacDecoderClsid = new("32d186a7-218f-4c75-8876-dd77273a8999"); // CLSID_CMSAACDecMFT
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);  // MF_E_TRANSFORM_NEED_MORE_INPUT
    private const int StreamChange = unchecked((int)0xC00D6D61);   // MF_E_TRANSFORM_STREAM_CHANGE
    private const int OutputBytes = 1 << 16;                       // plenty for 2048 samples x 8 channels x 16-bit

    private readonly IMFTransform _mft;
    private readonly int _inputRate;
    private long _time;
    private byte[] _out = new byte[OutputBytes];

    public AacDecoder(AdtsHeader header)
    {
        MediaFoundationApi.Startup();
        _inputRate = header.SampleRate;
        var type = Type.GetTypeFromCLSID(AacDecoderClsid, true)!;
        try { _mft = (IMFTransform)Activator.CreateInstance(type)!; }
        catch (Exception ex)
        {
            throw new NotSupportedException("Windows' AAC decoder isn't available on this PC (on \"N\" editions of Windows, install the Media Feature Pack). MP3 streams still work.", ex);
        }

        var input = MediaFoundationApi.CreateMediaType();
        input.SetGUID(MediaFoundationAttributes.MF_MT_MAJOR_TYPE, MediaTypes.MFMediaType_Audio);
        input.SetGUID(MediaFoundationAttributes.MF_MT_SUBTYPE, AudioSubtypes.MFAudioFormat_AAC);
        input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_SAMPLES_PER_SECOND, header.SampleRate);
        input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_NUM_CHANNELS, Math.Max(1, header.Channels));
        input.SetUINT32(MediaFoundationAttributes.MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        input.SetUINT32(MediaFoundationAttributes.MF_MT_AAC_PAYLOAD_TYPE, 1); // 1 = ADTS
        // The part of HEAACWAVEINFO after WAVEFORMATEX: payload type 1 (ADTS), profile "no preference" (0xFE).
        var userData = new byte[] { 1, 0, 0xFE, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        input.SetBlob(MediaFoundationAttributes.MF_MT_USER_DATA, userData, userData.Length);
        _mft.SetInputType(0, input, 0);
        Marshal.ReleaseComObject(input);

        ChooseOutput();
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
        _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, IntPtr.Zero);
    }

    public int SampleRate { get; private set; }
    public int Channels { get; private set; }

    /// <summary>The PCM from the last <see cref="Decode"/> (its return value says how many bytes).</summary>
    public byte[] Output => _out;

    /// <summary>Picks the decoder's 16-bit PCM output, and notes its rate and channels.</summary>
    private void ChooseOutput()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType t;
            try { _mft.GetOutputAvailableType(0, i, out t); }
            catch (COMException) { break; } // no more types
            var mt = new MediaType(t);
            if (mt.SubType == AudioSubtypes.MFAudioFormat_PCM && mt.BitsPerSample == 16)
            {
                _mft.SetOutputType(0, t, 0);
                SampleRate = mt.SampleRate;
                Channels = Math.Max(1, mt.ChannelCount);
                Marshal.ReleaseComObject(t);
                return;
            }
            Marshal.ReleaseComObject(t);
        }
        throw new NotSupportedException("Windows' AAC decoder offered no usable output for this stream.");
    }

    /// <summary>Decodes one ADTS frame. Returns how many PCM bytes are now in <see cref="Output"/> (0 is normal at first).</summary>
    public int Decode(byte[] frame)
    {
        var sample = MediaFoundationApi.CreateSample();
        var buffer = MediaFoundationApi.CreateMemoryBuffer(frame.Length);
        try
        {
            buffer.Lock(out IntPtr p, out _, out _);
            Marshal.Copy(frame, 0, p, frame.Length);
            buffer.Unlock();
            buffer.SetCurrentLength(frame.Length);
            sample.AddBuffer(buffer);
            long duration = 1024L * 10_000_000 / _inputRate; // 1024 samples per AAC frame, in 100 ns units
            sample.SetSampleTime(_time);
            sample.SetSampleDuration(duration);
            _time += duration;
            _mft.ProcessInput(0, sample, 0);
        }
        finally
        {
            Marshal.ReleaseComObject(buffer);
            Marshal.ReleaseComObject(sample);
        }

        int total = 0;
        for (int guard = 0; guard < 16; guard++)
        {
            int got = ReadOutput(total);
            if (got == 0) break;
            if (got > 0) total += got;
        }
        return total;
    }

    /// <summary>One output sample appended at <paramref name="at"/>: its byte count, 0 when the decoder wants more
    /// input, or -1 after a format change (output renegotiated, try again).</summary>
    private int ReadOutput(int at)
    {
        var data = new MFT_OUTPUT_DATA_BUFFER[1];
        var sample = MediaFoundationApi.CreateSample();
        var buffer = MediaFoundationApi.CreateMemoryBuffer(OutputBytes);
        sample.AddBuffer(buffer);
        data[0].pSample = sample;
        try
        {
            int hr = _mft.ProcessOutput(0, 1, data, out _);
            if (hr == NeedMoreInput) return 0;
            if (hr == StreamChange) { ChooseOutput(); return -1; }
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);

            data[0].pSample.ConvertToContiguousBuffer(out IMFMediaBuffer contiguous);
            try
            {
                contiguous.Lock(out IntPtr p, out _, out int length);
                if (_out.Length < at + length) Array.Resize(ref _out, at + length);
                Marshal.Copy(p, _out, at, length);
                contiguous.Unlock();
                return length;
            }
            finally { Marshal.ReleaseComObject(contiguous); }
        }
        finally
        {
            sample.RemoveAllBuffers();
            Marshal.ReleaseComObject(buffer);
            Marshal.ReleaseComObject(sample);
        }
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); } catch (Exception) { }
        try { Marshal.ReleaseComObject(_mft); } catch (Exception) { }
    }
}
