using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MindStudio.Engine;

/// <summary>What came out of a Mind WorkStation session, plus plain-language notes on anything that couldn't be carried over.</summary>
public sealed record MwsImportResult(Session Session, string Title, string Description, IReadOnlyList<string> Notes, double OriginalLengthSec);

/// <summary>
/// Reads Mind WorkStation 1.x session files (*.mws, plain XML) into a Mind Studio session.
/// Only the parts Mind Studio can play are imported:
/// the beat program, amplitude entrainment / band selector / pitch panning / autopan on sound beds, and tone layers.
/// Light, screen and biofeedback tracks are skipped, and MWS's own sound files (.npsnd) are not included in .mws files,
/// so the user's own music takes their place.
/// </summary>
public static class MwsImporter
{
    // Track types (track/properties/type).
    private const int TrackSound = 0, TrackNoise = 1, TrackTones = 2, TrackAudioStrobe = 3, TrackScreen = 4, TrackMindSpa = 5, TrackEntrainment = 501;

    // Effect types (effect/properties/type).
    private const int FxVolume = 10, FxPitchPanIntensity = 22, FxAmpIntensity = 23, FxAutoPanIntensity = 25,
                      FxPitchPanWave = 42, FxAmpWave = 43, FxAutoPanWave = 45, FxBandSelector = 401;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static MwsImportResult Load(string path) =>
        Parse(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path));

    public static MwsImportResult Parse(string xml, string title)
    {
        XElement root;
        try { root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("The file is empty."); }
        catch (System.Xml.XmlException ex) { throw new InvalidDataException("This isn't a readable Mind WorkStation session (the XML is damaged).", ex); }
        if (root.Name.LocalName != "session")
            throw new InvalidDataException("This isn't a Mind WorkStation session (no <session> element).");

        var notes = new List<string>();
        var props = root.Element("properties");
        double lengthSec = Math.Max(10, Num(props?.Element("length")?.Value, 30) * 60);
        string description = RtfToText(props?.Element("description")?.Value ?? "");

        var session = new Session { LengthSec = lengthSec, MusicPath = null };
        var s = session.Settings;
        // Start from "nothing on": only what the MWS session uses gets switched on.
        s.VolumePulse.Enabled = false;
        s.FilterPulse.Enabled = false;
        s.StereoPulse.Enabled = false;
        s.PitchPan.Enabled = false;
        s.Band.Enabled = false;
        s.Tones = new List<ToneLayer> { new() { Enabled = false }, new() { Enabled = false } };
        s.EaseInSec = Math.Max(5, Num(props?.Element("fadein")?.Value, 10));
        s.EaseOutSec = Math.Max(5, Num(props?.Element("fadeout")?.Value, 10));

        // ── Entrainment programs ──
        var programs = new Dictionary<string, List<BeatNode>>(StringComparer.OrdinalIgnoreCase);
        var programOrder = new List<string>();
        bool hadCurves = false, hadOutOfRange = false;
        foreach (var track in Tracks(root, "controllers").Where(t => TrackType(t) == TrackEntrainment))
        {
            string id = TrackId(track);
            var nodes = new List<BeatNode>();
            foreach (var block in Blocks(track))
            {
                double blockStart = Time(BlockProps(block)?.Element("start")?.Value);
                foreach (var n in NodeList(block))
                {
                    double hz = Num(n.Attribute("value")?.Value, 10);
                    if (hz < BeatProgram.MinHz || hz > BeatProgram.MaxHz) hadOutOfRange = true;
                    if (n.Attribute("ramp_type")?.Value is "2" or "3") hadCurves = true;
                    nodes.Add(new BeatNode(blockStart + Time(n.Attribute("time")?.Value), Math.Clamp(hz, BeatProgram.MinHz, BeatProgram.MaxHz)));
                }
            }
            if (nodes.Count == 0) continue;
            nodes.Sort((a, b) => a.TimeSec.CompareTo(b.TimeSec));
            if (!programs.ContainsKey(id)) programOrder.Add(id);
            programs[id] = nodes;
        }

        // Which program drives which content track, and in which ear.
        var content = Tracks(root, "content").ToList();
        var uses = content
            .SelectMany(t => t.Element("properties")?.Element("ent_controllers")?.Elements("ent_controller_params") ?? Enumerable.Empty<XElement>())
            .Select(p => (Ear: (int)Num(p.Element("ent_control_type")?.Value, 0),
                          Id: p.Element("graph_control_params")?.Element("track_control_params")?.Element("track_id")?.Value?.Trim() ?? ""))
            .Where(u => programs.ContainsKey(u.Id))
            .ToList();

        string? chosen = null;
        string? preferred = props?.Element("gui_properties")?.Element("default_entrainment_track")?.Value?.Trim();
        // Prefer a program that feeds both ears; then the right ear (left brain, usually the "main" one); then MWS's default track.
        chosen = uses.Where(u => u.Ear == 0).Select(u => u.Id).GroupBy(x => x).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key
              ?? uses.Where(u => u.Ear == 1).Select(u => u.Id).FirstOrDefault()
              ?? (preferred != null && programs.ContainsKey(preferred) ? preferred : null)
              ?? programOrder.FirstOrDefault();

        if (chosen != null)
        {
            session.Program = new BeatProgram { Nodes = programs[chosen] };
            var others = programOrder.Where(p => !p.Equals(chosen, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0)
                notes.Add($"This session has {programOrder.Count} beat programs (\"{string.Join("\", \"", programOrder)}\"), for example a different rate in each ear. Mind Studio plays one program, so it uses \"{chosen}\".");
        }
        else
        {
            session.Program = new BeatProgram { Nodes = { new BeatNode(0, 10), new BeatNode(lengthSec, 10) } };
            notes.Add("No beat program was found, so a steady 10 Hz was used.");
        }
        if (hadCurves) notes.Add("Some ramps were curved or stepped in Mind WorkStation. Mind Studio glides in straight lines between the same points.");
        if (hadOutOfRange) notes.Add($"Some beat rates were outside {BeatProgram.MinHz}–{BeatProgram.MaxHz} Hz and were clamped to that range.");

        // ── Content tracks ──
        double ampDepth = 0, ampShape = 0, pitchDepth = 0, autoPanDepth = 0, autoPanShape = 0;
        (double Low, double High)? band = null;
        bool hasSoundBed = false, bedWithoutEntrainment = false;
        var soundFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new SortedSet<string>();
        int toneIndex = 0;

        foreach (var track in content)
        {
            int type = TrackType(track);
            if (Bool(track.Element("properties")?.Element("muted")?.Value)) continue;
            switch (type)
            {
                case TrackSound:
                case TrackNoise:
                {
                    hasSoundBed = true;
                    bool entrained = false;
                    foreach (var block in Blocks(track))
                    {
                        var bp = BlockProps(block);
                        if (bp?.Element("soundfile_parameters")?.Element("filepath")?.Value?.Trim() is { Length: > 0 } fp) soundFiles.Add(fp);
                        else if (bp?.Element("ambience_parameters") != null) soundFiles.Add("Mind WorkStation's built-in ambience (wind, birds, chimes, ...)");
                        else if (type == TrackNoise) soundFiles.Add("generated noise");

                        if (MaxEffect(block, FxAmpIntensity) is { } amp)
                        {
                            entrained = true;
                            if (amp > ampDepth) { ampDepth = amp; ampShape = WaveSharpness(block, FxAmpWave); }
                        }
                        if (MaxEffect(block, FxPitchPanIntensity) is { } pp) { entrained = true; pitchDepth = Math.Max(pitchDepth, pp); }
                        if (MaxEffect(block, FxAutoPanIntensity) is { } ap)
                        {
                            entrained = true;
                            if (ap > autoPanDepth) { autoPanDepth = ap; autoPanShape = WaveSharpness(block, FxAutoPanWave); }
                        }
                        if (band == null && FirstBand(block) is { } b) band = b;
                    }
                    if (!entrained) bedWithoutEntrainment = true;
                    break;
                }
                case TrackTones:
                    foreach (var block in Blocks(track))
                    {
                        var bp = BlockProps(block);
                        int gen = (int)Num(bp?.Element("tonegen_properties")?.Element("tonegen_type")?.Value, 1);
                        var pitches = NodeList(block).Select(n => Num(n.Attribute("value")?.Value, 200)).Where(p => p > 0).ToList();
                        double pitch = pitches.Count > 0 ? pitches[0] : 200;
                        double volPct = MaxEffect(block, FxVolume) ?? 20;
                        double? amp = MaxEffect(block, FxAmpIntensity);
                        string name = bp?.Element("id")?.Value?.Trim() ?? "tone";

                        ToneKind kind;
                        switch (gen)
                        {
                            case 2: kind = ToneKind.Binaural; break;
                            case 3: kind = ToneKind.Monaural; break;
                            case 4:
                                kind = ToneKind.Monaural;
                                notes.Add($"\"{name}\" is a Harmonic Box X tone, which Mind Studio doesn't have yet. It was imported as a monaural beat.");
                                break;
                            default:
                                if (amp != null) kind = ToneKind.Isochronic;
                                else if (MaxEffect(block, FxPitchPanIntensity) != null)
                                {
                                    // Pitch panning a pure tone gives each ear a slightly different pitch: a binaural beat.
                                    kind = ToneKind.Binaural;
                                    notes.Add($"\"{name}\" was a pitch-panned tone in Mind WorkStation. That is a binaural beat, so it was imported as one (headphones needed).");
                                }
                                else if (MaxEffect(block, FxAutoPanIntensity) != null)
                                {
                                    kind = ToneKind.Isochronic;
                                    notes.Add($"\"{name}\" was a tone panned left and right at the beat rate. Mind Studio can't pan tones yet, so it was imported as an isochronic tone, which pulses at the same rate.");
                                }
                                else
                                {
                                    notes.Add($"\"{name}\" is a plain tone with no entrainment of its own, so it was skipped.");
                                    continue;
                                }
                                break;
                        }

                        if (toneIndex >= s.Tones.Count)
                        {
                            notes.Add($"Mind Studio has two tone layers, so \"{name}\" was left out.");
                            continue;
                        }
                        if (pitches.Distinct().Count() > 1)
                            notes.Add($"The pitch of \"{name}\" changes over the session ({pitches.Min():0.#}–{pitches.Max():0.#} Hz). Mind Studio holds one pitch, so it uses {pitch:0.#} Hz.");

                        var layer = s.Tones[toneIndex++];
                        layer.Enabled = true;
                        layer.Kind = kind;
                        layer.PitchHz = Math.Clamp(pitch, 40, 1200);
                        // MWS tone volume is a percentage of full scale.
                        layer.VolumeDb = Math.Clamp(20 * Math.Log10(Math.Max(volPct, 0.1) / 100.0), -60, -6);
                        if (kind == ToneKind.Isochronic)
                            layer.Sharpness = amp != null ? WaveSharpness(block, FxAmpWave) : WaveSharpness(block, FxAutoPanWave);
                    }
                    break;
                case TrackAudioStrobe: skipped.Add("AudioStrobe light track"); break;
                case TrackScreen: skipped.Add("screen flashing / visualization track"); break;
                case TrackMindSpa: skipped.Add("MindSpa light track"); break;
                default: skipped.Add($"track type {type}"); break;
            }
        }

        if (ampDepth > 0)
        {
            s.VolumePulse.Enabled = true;
            s.VolumePulse.Depth = Math.Clamp(ampDepth / 100.0, 0, 1);
            s.VolumePulse.Sharpness = ampShape;
        }
        if (pitchDepth > 0)
        {
            s.PitchPan.Enabled = true;
            s.PitchPan.Depth = Math.Clamp(pitchDepth / 100.0, 0, 1);
        }
        if (autoPanDepth > 0)
        {
            s.StereoPulse.Enabled = true;
            s.StereoPulse.Depth = Math.Clamp(autoPanDepth / 100.0, 0, 1);
            s.StereoPulse.Sharpness = autoPanShape;
        }
        if (band is { } bnd)
        {
            s.Band.Enabled = true;
            s.Band.LowHz = Math.Clamp(bnd.Low, 20, 10000);
            s.Band.HighHz = Math.Clamp(Math.Max(bnd.High, bnd.Low + 10), 40, 18000);
        }

        if (soundFiles.Count > 0)
            notes.Add($"The original played {string.Join(", ", soundFiles)}. Those sounds aren't inside .mws files, so open your own music for them to entrain.");
        if (!hasSoundBed)
            notes.Add("The original has no music or sound bed, only tones. Entraining the music is switched off; turn on Volume pulse if you add music.");
        else if (bedWithoutEntrainment && ampDepth == 0 && pitchDepth == 0 && autoPanDepth == 0)
            notes.Add("The original's sound bed plays as a plain background with no entrainment in it, so only the tones carry the beat.");
        if (skipped.Count > 0)
            notes.Add($"Skipped (no light or screen output yet): {string.Join(", ", skipped)}.");
        if (root.Element("engines")?.HasElements == true)
            notes.Add("This is a biofeedback session. Mind Studio doesn't read biofeedback devices, so it plays as a fixed program.");

        return new MwsImportResult(session, title, description, notes, lengthSec);
    }

    /// <summary>
    /// Turns an imported session's beat program into a preset (times as fractions, so it stretches to fit any music).
    /// Only the program is kept; opening the .mws file itself also brings its tones and pulse settings.
    /// </summary>
    public static Preset ToPreset(MwsImportResult r, string namePrefix = "MWS: ")
    {
        double len = Math.Max(1, r.OriginalLengthSec);
        var shape = r.Session.Program.Nodes
            .Select(n => (Fraction: Math.Clamp(n.TimeSec / len, 0, 1), n.Hz))
            .ToList();
        if (shape.Count == 0) shape.Add((0, 10));
        if (shape[^1].Fraction < 1) shape.Add((1, shape[^1].Hz)); // hold the last rate to the end
        double lo = shape.Min(p => p.Hz), hi = shape.Max(p => p.Hz);
        string range = Math.Abs(hi - lo) < 0.01 ? $"steady {lo:0.##} Hz" : $"{shape[0].Hz:0.##} Hz start, {lo:0.##}–{hi:0.##} Hz range";
        return new Preset(namePrefix + r.Title,
            $"From your local .mws session: {range}, {len / 60:0.#} min in the original, stretched to fit. Open the .mws file to also get its tones.",
            shape.Select(p => (p.Fraction, p.Hz)).ToArray());
    }

    /// <summary>Reads every *.mws directly inside <paramref name="folder"/> (not subfolders) as presets, sorted by name. Unreadable files are skipped.</summary>
    public static List<Preset> LoadPresets(string folder)
    {
        var list = new List<Preset>();
        if (!Directory.Exists(folder)) return list;
        foreach (var file in Directory.EnumerateFiles(folder, "*.mws", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try { list.Add(ToPreset(Load(file))); }
            catch (Exception) { /* not a readable session: skip it */ }
        }
        return list;
    }

    // ───────────────────────── helpers ─────────────────────────

    private static IEnumerable<XElement> Tracks(XElement root, string section) =>
        root.Element(section)?.Elements("track") ?? Enumerable.Empty<XElement>();

    private static int TrackType(XElement track) => (int)Num(track.Element("properties")?.Element("type")?.Value, -1);
    private static string TrackId(XElement track) => track.Element("properties")?.Element("id")?.Value?.Trim() ?? "";
    private static IEnumerable<XElement> Blocks(XElement track) => track.Element("blocks")?.Elements("block") ?? Enumerable.Empty<XElement>();
    private static XElement? BlockProps(XElement block) => block.Element("properties");
    private static IEnumerable<XElement> NodeList(XElement owner) => owner.Element("nodes")?.Elements("node") ?? Enumerable.Empty<XElement>();

    private static IEnumerable<XElement> Effects(XElement block, int type) =>
        (block.Element("effects")?.Elements("effect") ?? Enumerable.Empty<XElement>())
        .Where(e => (int)Num(e.Element("properties")?.Element("type")?.Value, -1) == type);

    /// <summary>The largest node value of an effect in a block, or null if the block doesn't have that effect.</summary>
    private static double? MaxEffect(XElement block, int type)
    {
        var values = Effects(block, type).SelectMany(NodeList).Select(n => Num(n.Attribute("value")?.Value, 0)).ToList();
        return values.Count > 0 ? values.Max() : null;
    }

    private static (double Low, double High)? FirstBand(XElement block)
    {
        var b = Effects(block, FxBandSelector)
            .SelectMany(e => e.Element("elements")?.Elements("element") ?? Enumerable.Empty<XElement>())
            .SelectMany(el => el.Element("bandpass_properties")?.Element("bands")?.Elements("band") ?? Enumerable.Empty<XElement>())
            .FirstOrDefault();
        if (b == null) return null;
        double lo = Num(b.Attribute("low")?.Value, 200), hi = Num(b.Attribute("high")?.Value, 700);
        return lo < hi ? (lo, hi) : (hi, lo);
    }

    /// <summary>
    /// Turns an MWS custom waveform into Mind Studio's 0..1 "smooth ↔ sharp" value.
    /// A sine averages |level| ≈ 0.64 of full scale and a square 1.0, so we place the shape on that line.
    /// </summary>
    private static double WaveSharpness(XElement block, int waveType)
    {
        var levels = Effects(block, waveType)
            .SelectMany(e => e.Element("elements")?.Elements("element") ?? Enumerable.Empty<XElement>())
            .SelectMany(el => el.Element("waveform_properties")?.Element("waveform_nodes")?.Elements("wf_node") ?? Enumerable.Empty<XElement>())
            .Select(n => Math.Abs(Num(n.Attribute("level")?.Value, 0)) / 100.0)
            .ToList();
        if (levels.Count < 3) return 0;
        double mean = levels.Average();
        return Math.Round(Math.Clamp((mean - 0.64) / (1.0 - 0.64), 0, 1), 2);
    }

    private static double Num(string? text, double fallback) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, Inv, out var v) && double.IsFinite(v) ? v : fallback;

    private static bool Bool(string? text) => string.Equals(text?.Trim(), "True", StringComparison.OrdinalIgnoreCase);

    /// <summary>MWS times are .NET TimeSpans: "hh:mm:ss" or "hh:mm:ss.fffffff".</summary>
    private static double Time(string? text) =>
        TimeSpan.TryParse(text?.Trim(), Inv, out var t) ? Math.Max(0, t.TotalSeconds) : 0;

    /// <summary>Very small RTF-to-text conversion, enough for MWS session descriptions.</summary>
    public static string RtfToText(string rtf)
    {
        if (!rtf.TrimStart().StartsWith("{\\rtf", StringComparison.Ordinal)) return rtf.Trim();
        string t = Regex.Replace(rtf, @"\{\\(fonttbl|colortbl|stylesheet|\*)[^{}]*(\{[^{}]*\}[^{}]*)*\}", "");
        t = Regex.Replace(t, @"\\par[d]?\b ?", m => m.Value.StartsWith("\\pard") ? "" : "\n");
        // MWS used \caps for small capitals ("REQUIRE\caps d devices\caps0"); show those runs in capitals.
        // Only the text is capitalised (control words inside the run stay as they are), and "{}" keeps a control word
        // just before the run (like \b in "\b\caps Description") from swallowing the text that now follows it.
        t = Regex.Replace(t, @"\\caps\b ?(.*?)\\caps0\b ?",
            m => "{}" + Regex.Replace(m.Groups[1].Value, @"(\\[a-zA-Z]+-?\d* ?)|([^\\]+)",
                     w => w.Groups[1].Success ? w.Value : w.Value.ToUpperInvariant()) + "{}",
            RegexOptions.Singleline);
        t = Regex.Replace(t, @"\\'([0-9a-fA-F]{2})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        t = Regex.Replace(t, @"\\[a-zA-Z]+-?\d* ?", "");
        t = t.Replace("{", "").Replace("}", "").Replace("\\\\", "\\");
        t = Regex.Replace(t, @"[ \t]+", " ");
        t = Regex.Replace(t, @" *\n *", "\n");
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }
}
