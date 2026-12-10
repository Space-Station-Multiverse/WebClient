using System.Buffers.Binary;
using Robust.Shared.Audio.Midi;

namespace SSMV.WebClient.Audio.Midi;

/// <summary>
/// Minimal Standard MIDI File (SMF, format 0/1) parser used to sequence MIDI files for the web
/// soft-synth. Replaces the Fluidsynth player on the browser, where there is no native library.
/// Produces a time-ordered event list (in microseconds from the start of the file) by applying the
/// file's own tempo map.
/// </summary>
internal static class SmfParser
{
    /// <summary>A single parsed event: the absolute time (microseconds) and the event.</summary>
    public readonly struct ParsedEvent
    {
        public readonly long TimeUs;
        public readonly RobustMidiEvent MidiEvent;

        public ParsedEvent(long timeUs, RobustMidiEvent midiEvent)
        {
            TimeUs = timeUs;
            MidiEvent = midiEvent;
        }
    }

    public sealed class Song
    {
        public List<ParsedEvent> Events = new();
        public long TotalTicks;
    }

    public static Song? Parse(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        if (data.Length < 14 || !data.Slice(offset, 4).SequenceEqual("MThd"u8))
            return null;

        offset += 4;
        var headerLength = ReadBE32(data, ref offset);
        if (headerLength < 6)
            return null;

        var format = ReadBE16(data, ref offset);
        var trackCount = ReadBE16(data, ref offset);
        var division = ReadBE16(data, ref offset);
        if (division == 0)
            return null;

        // SMPTE division (high bit set) is unusual; fall back to a nominal PPQN mapping.
        var ticksPerQuarter = (division & 0x8000) != 0 ? 480 : division | 0;

        offset += (int)headerLength - 6;
        if (offset + 7 > data.Length)
            return null;

        var song = new Song();
        long globalMaxTicks = 0;

        for (var track = 0; track < trackCount; track++)
        {
            if (offset + 8 > data.Length)
                break;

            if (!data.Slice(offset, 4).SequenceEqual("MTrk"u8))
                break;

            offset += 4;
            var trackLength = ReadBE32(data, ref offset);
            var trackEnd = offset + (int)trackLength;
            if (trackEnd > data.Length)
                trackEnd = data.Length;

            // Running status is NOT carried across track boundaries per spec; reset per track.
            var runningStatus = 0;
            var runningCommand = (int)RobustMidiCommand.SystemMessage;

            long cumTicks = 0;
            long cumUs = 0;
            var tempoUs = 500000L; // default: 120 BPM
            var usPerTick = tempoUs / (double)ticksPerQuarter;

            while (offset < trackEnd)
            {
                // delta time (variable length)
                var (delta, ok) = ReadVarint(data, ref offset);
                if (!ok) break;

                cumTicks += delta;
                cumUs += (long)(delta * usPerTick);

                if (offset >= trackEnd)
                    break;

                var status = data[offset++];

                // SysEx: skip payload.
                if (status == 0xF0 || status == 0xF7)
                {
                    var (len, ok2) = ReadVarint(data, ref offset);
                    if (!ok2) break;
                    offset = Math.Min(offset + (int)len, trackEnd);
                    continue;
                }

                // Meta event.
                if (status == 0xFF)
                {
                    if (offset >= trackEnd) break;
                    var metaType = data[offset++];
                    var (len, ok3) = ReadVarint(data, ref offset);
                    if (!ok3) break;

                    if (metaType == 0x51 && len == 3 && offset + 3 <= trackEnd)
                    {
                        // Set Tempo (microseconds per quarter note)
                        tempoUs = (data[offset] << 16) | (data[offset + 1] << 8) | data[offset + 2];
                        if (tempoUs > 0)
                            usPerTick = tempoUs / (double)ticksPerQuarter;
                    }

                    offset = Math.Min(offset + (int)len, trackEnd);
                    if (metaType == 0x2F)
                        break; // End Of Track
                    continue;
                }

                // Channel message (may be running status).
                if ((status & 0x80) == 0)
                {
                    if ((runningStatus & 0x80) == 0)
                        break; // no running status to apply
                    status = (byte)runningStatus;
                    runningCommand = status;
                    offset--;
                }
                else
                {
                    runningStatus = status;
                    runningCommand = status;
                }

                if (offset >= trackEnd)
                    break;

                var command = status & 0xF0;
                var channel = status & 0x0F;

                byte data1;
                byte data2 = 0;
                switch (command)
                {
                    case (int)RobustMidiCommand.NoteOff:
                    case (int)RobustMidiCommand.NoteOn:
                    case (int)RobustMidiCommand.AfterTouch:
                    case (int)RobustMidiCommand.ControlChange:
                    case (int)RobustMidiCommand.PitchBend:
                        data1 = data[offset++];
                        if (offset < trackEnd)
                        {
                            var v = data[offset];
                            if (v < 0x80)
                            {
                                data2 = v;
                                offset++;
                            }
                        }
                        break;
                    case (int)RobustMidiCommand.ProgramChange:
                    case (int)RobustMidiCommand.ChannelPressure:
                        data1 = data[offset++];
                        break;
                    default:
                        // Unknown/SystemCommon on a channel; skip a nominal 2 bytes.
                        offset = Math.Min(offset + 2, trackEnd);
                        continue;
                }

                // Skip NoteOn velocity-0 duplicates? No: velocity 0 is a NoteOff; keep semantics.
                song.Events.Add(new ParsedEvent(
                    cumUs,
                    new RobustMidiEvent((byte)status, data1, data2, (uint)cumTicks)));

                if (cumTicks > globalMaxTicks)
                    globalMaxTicks = cumTicks;
            }

            offset = Math.Min(offset, trackEnd);
        }

        if (song.Events.Count == 0)
            return null;

        // Merge the per-track streams into global chronological order (format 1 tracks run in
        // parallel; stable sort preserves tie order so track 0's setup events run first).
        song.Events.Sort((a, b) => a.TimeUs.CompareTo(b.TimeUs));
        song.TotalTicks = globalMaxTicks;
        return song;
    }

    private static (int Value, bool Ok) ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        // SMF variable-length quantities are big-endian: the first byte is the MOST significant
        // group of 7 bits, and every byte except the last has the high bit set.
        int value = 0;
        for (var i = 0; i < 4; i++)
        {
            if (offset >= data.Length)
                return (0, false);
            var b = data[offset++];
            value = (value << 7) | (b & 0x7F);
            if ((b & 0x80) == 0)
                return (value, true);
        }
        return (value, true);
    }

    private static uint ReadBE32(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        return value;
    }

    private static ushort ReadBE16(ReadOnlySpan<byte> data, ref int offset)
    {
        var value = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        return value;
    }
}
