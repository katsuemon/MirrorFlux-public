using System.Reflection;
using MirrorFlux.Controls;
using MirrorFlux.Services.Music;

internal static class KeyboardNoteFollowRegression
{
    internal static void Run(string? file = null)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { Verify(); VerifyTiedPortamento(); if (file != null) VerifyFile(file); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) throw failure;
        Console.WriteLine("PASS Mini/full lamps follow legato notes for software and hardware; continuous pitch marker remains independent");
    }
    private static void Verify()
    {
        foreach (bool hardware in new[] { false, true })
        {
            var mini = new MusicKeyboardDisplay(); var full = new MusicKeyboardRowsDisplay();
            void Send(int note, double pitch, bool on = true)
            {
                var state = new MusicChannelSnapshot { Id = "FM1", ChipName = "YM2151", Kind = MusicChannelKind.Fm,
                    IsInUse = true, IsKeyOn = on, NoteNumber = note, Pitch = pitch, KeyGeneration = 7, IsHardwareOutput = hardware };
                mini.SetChannels([state]); full.SetChannels([state]);
            }
            T Read<T>(object o, string field) => (T)o.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;
            Send(60, 60); Send(64, 64);
            if (!Read<IReadOnlySet<int>>(mini, "_notes").SetEquals([76]) || Read<int?[]>(full, "_heldNote")[0] != 64)
                throw new Exception("Lamp stayed on attack note during same-generation legato");
            if (hardware && !Read<IReadOnlySet<int>>(mini, "_ndNotes").SetEquals([76])) throw new Exception("Hardware lamp did not follow");
            Send(60, 60); Send(60, 64);
            if (!Read<IReadOnlySet<int>>(mini, "_notes").SetEquals([72]) || Read<int?[]>(full, "_heldNote")[0] != 60)
                throw new Exception("Ascending portamento moved the green start-note lamp");
            Send(60, 57);
            if (!Read<IReadOnlySet<int>>(mini, "_notes").SetEquals([72]) || Read<int?[]>(full, "_heldNote")[0] != 60)
                throw new Exception("Descending portamento moved the green start-note lamp");
            if (Math.Abs(Read<double[]>(mini, "_smoothedPitches")[0] - 57) > .001 ||
                Math.Abs(Read<double[]>(full, "_smoothedPitches")[0] - 57) > .001)
                throw new Exception("Portamento cents marker did not move independently");
            if (hardware && !Read<IReadOnlySet<int>>(mini, "_ndNotes").SetEquals([72])) throw new Exception("Hardware start-note lamp moved");
            Send(64, 64.4);
            if (!Read<IReadOnlySet<int>>(mini, "_notes").SetEquals([76]) || Read<int?[]>(full, "_heldNote")[0] != 64)
                throw new Exception("Fine vibrato incorrectly moved the note lamp");
            Send(60, 60);
            if (!Read<IReadOnlySet<int>>(mini, "_notes").SetEquals([72]) || Read<int?[]>(full, "_heldNote")[0] != 60)
                throw new Exception("Descending legato did not follow");
            Send(60, 60, false);
            if (Read<IReadOnlySet<int>>(mini, "_notes").Count != 0 || Read<int?[]>(full, "_heldNote")[0] != null)
                throw new Exception("Key-off lamp not cleared");
        }
    }
    private static void VerifyTiedPortamento()
    {
        // F4 -> F5, tied to F5 -> F4: 48 ticks per segment, 1/4 semitone/tick.
        byte[] score = MdxRegression.CreateScore([
            0xfd, 0, 0xfb, 15, 0xff, 200,
            0xf7, 0xf2, 0x10, 0x00, 0xb2, 47,
            0xf2, 0xf0, 0x00, 0xbe, 47, 0xf1, 0]);
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".mdx");
        try
        {
            System.IO.File.WriteAllBytes(path, score);
            using var provider = new MdxWaveProvider(path, settings: new MirrorFlux.Models.AppSettings { Nd8Ndsif = false });
            var mini = new MusicKeyboardDisplay(); var full = new MusicKeyboardRowsDisplay();
            var bytes = new byte[64 * 4];
            double lowStart = double.NaN, highStart = double.NaN, previous = double.NaN;
            int generation = -1, previousNote = -1; bool rose = false, fell = false;
            for (int frame = 0; frame < 4 * 44100 && !provider.Ended; frame += 64)
            {
                provider.Read(bytes, 0, bytes.Length);
                var c = provider.Snapshot().Channels[0];
                if (!c.IsKeyOn || c.Pitch is not double pitch || c.NoteNumber is not int note) continue;
                if (generation < 0) generation = c.KeyGeneration;
                if (c.KeyGeneration != generation) throw new Exception("Tied portamento retriggered key-on");
                mini.SetChannels([c]); full.SetChannels([c]);
                var held = (int?[])typeof(MusicKeyboardRowsDisplay).GetField("_heldNote", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(full)!;
                var lit = (IReadOnlySet<int>)typeof(MusicKeyboardDisplay).GetField("_notes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(mini)!;
                if (held[0] != note || !lit.SetEquals([note + 12])) throw new Exception("Tied segment start-note highlight incorrect");
                if (note == 65)
                {
                    if (double.IsNaN(lowStart))
                    {
                        lowStart = pitch;
                        if (Math.Abs(pitch - 65) > .25) throw new Exception("MDX F4 display is not in the sounding octave");
                    }
                    if (previousNote == note && pitch < previous - .01) throw new Exception("Ascending cents marker wrapped back during portamento");
                    rose |= pitch > lowStart + 10;
                }
                else if (note == 77)
                {
                    if (double.IsNaN(highStart))
                    {
                        highStart = pitch;
                        if (Math.Abs(pitch - 77) > .25) throw new Exception("MDX tied F5 display is not in the sounding octave");
                    }
                    if (previousNote == note && pitch > previous + .01) throw new Exception("Descending cents marker wrapped forward during portamento");
                    fell |= pitch < highStart - 10;
                }
                else throw new Exception("Unexpected portamento score note");
                previous = pitch; previousNote = note;
            }
            if (!rose || !fell) throw new Exception("Both octave portamento segments must be observed");
            Console.WriteLine("PASS tied octave portamento: fixed F4/F5 green per segment, uninterrupted key-on, continuous up/down cents marker");
        }
        finally { System.IO.File.Delete(path); }
    }

    private static void VerifyFile(string path)
    {
        using var provider = new MdxWaveProvider(path, settings: new MirrorFlux.Models.AppSettings { Nd8Ndsif = false });
        var mini = new MusicKeyboardDisplay(); var full = new MusicKeyboardRowsDisplay();
        var bytes = new byte[256 * 4]; int changes = 0, up = 0, down = 0;
        MusicChannelSnapshot[] previous = [];
        for (int frame = 0; frame < 60 * 44100 && !provider.Ended; frame += 256)
        {
            provider.Read(bytes, 0, bytes.Length);
            var channels = provider.Snapshot().Channels;
            mini.SetChannels(channels); full.SetChannels(channels);
            var held = (int?[])typeof(MusicKeyboardRowsDisplay).GetField("_heldNote", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(full)!;
            for (int i = 0; i < Math.Min(8, channels.Length); i++)
            {
                var c = channels[i];
                if (!c.IsKeyOn || c.NoteNumber is not int note) continue;
                if (held[i] != note) throw new Exception("Real MDX green lamp left the score/start note");
                if (i < previous.Length && previous[i].IsKeyOn && previous[i].KeyGeneration == c.KeyGeneration &&
                    previous[i].NoteNumber == c.NoteNumber && MusicPitch.Display(previous[i]) is double old &&
                    MusicPitch.Display(c) is double pitch && Math.Round(old) != Math.Round(pitch))
                {
                    changes++; if (pitch > old) up++; else down++;
                    foreach (object keyboard in new object[] { mini, full })
                    {
                        var shown = (double[])keyboard.GetType().GetField("_smoothedPitches", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(keyboard)!;
                        if (Math.Abs(shown[i] - pitch) > .001) throw new Exception("Real MDX cents marker did not follow portamento");
                    }
                }
            }
            previous = channels;
        }
        if (changes == 0) throw new Exception("No same-note portamento observed in first 60 seconds");
        Console.WriteLine($"PASS {System.IO.Path.GetFileName(path)}: first 60s, same-note sustained pitch changes={changes}, up={up}, down={down}");
    }

}
