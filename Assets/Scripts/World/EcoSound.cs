using System;
using System.Collections.Generic;
using UnityEngine;
using Random = UnityEngine.Random;

// GDD §13/§15.2: the one place every sound goes through. A cue is a name ("tool.hit"); its recordings are the clips in
// Resources/EcoAudio/<name>/ and several clips there become random variations. A cue without recordings plays its
// generated fallback, or nothing. World cues are heard from the player, pause with the game and dip under warnings.
public sealed class EcoSound : MonoBehaviour
{
    public enum Bus { Effects, Ambient, Interface, Music }

    public sealed class Cue
    {
        public Bus bus = Bus.Effects;
        public float volume = 0.7f, pitchSpread = 0.06f, minGap = 0.05f, range = 32f;
        public int maxVoices = 4;
        /// <summary>Also heard on the pause screen (rewards, results).</summary>
        public bool whilePaused;
        /// <summary>Important cues may take the voice of a less important one when all voices are busy.</summary>
        public int priority = 1;
        public Func<AudioClip> fallback;

        internal AudioClip[] clips;
        internal int lastClip = -1;
        internal float readyAt;
    }

    private sealed class Voice
    {
        public AudioSource source; public Cue cue; public float gain, startedAt; public bool held;
    }

    private sealed class LoopVoice
    {
        public AudioSource source; public Cue cue; public float target, gain; public int frame;
    }

    private const int VoiceCount = 24;
    private static readonly Dictionary<string, Cue> cues = new Dictionary<string, Cue>();
    private static EcoSound current;
    private readonly List<Voice> voices = new List<Voice>();
    private readonly Dictionary<(string, int), LoopVoice> loops = new Dictionary<(string, int), LoopVoice>();
    private readonly List<(string, int)> dead = new List<(string, int)>();
    private Transform ears;
    private AudioListener listener;
    private PlayerController player;
    private Camera view;
    private float nextScan, duckUntil, duckTo = 1f, duck = 1f;

    /// <summary>1 normally, lower while a warning plays: music and ambience multiply their volume by it.</summary>
    public static float DuckLevel => current != null ? current.duck : 1f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetState() { cues.Clear(); current = null; AudioListener.pause = false; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Boot()
    {
        if (current != null) return;
        var go = new GameObject("Eco Sound");
        DontDestroyOnLoad(go);
        current = go.AddComponent<EcoSound>();
        go.AddComponent<EcoSoundscape>();
    }

    private void Awake()
    {
        EcoAudio.LoadSettings();
        EcoSoundscape.RegisterCues();
        ears = new GameObject("Eco Listener").transform;
        ears.SetParent(transform, false);
        listener = ears.gameObject.AddComponent<AudioListener>();
        for (int i = 0; i < VoiceCount; i++) voices.Add(new Voice { source = NewSource("Voice " + i) });
        Scan();
    }

    private void OnDestroy() { if (current == this) current = null; }

    // ------------------------------------------------------------------ public API

    /// <summary>Registers how a cue behaves. Cues nobody registered still play with the default settings.</summary>
    public static void Register(string id, Cue cue) { cues[id] = cue; }

    /// <summary>True when the cue has a recording or a generated fallback.</summary>
    public static bool Has(string id) => Clips(id, Find(id)).Length > 0;

    /// <summary>Plays a cue at a place in the world.</summary>
    public static bool Play(string id, Vector3 position, float volume = 1f, float pitch = 1f) => current != null && current.Begin(id, position, true, volume, pitch);

    /// <summary>Plays a cue that belongs to no place: interface, rewards, warnings.</summary>
    public static bool Play(string id, float volume = 1f, float pitch = 1f) => current != null && current.Begin(id, Vector3.zero, false, volume, pitch);

    /// <summary>Keeps a loop going. Call every frame while it should sound; it fades out by itself once calls stop.</summary>
    public static void Hold(string id, int owner, Vector3 position, float volume = 1f, float pitch = 1f)
    { if (current != null) current.KeepLoop(id, (id, owner), position, volume, pitch); }

    /// <summary>Lowers music and ambience for a moment so a warning is heard (GDD_v4 "Ses ve müzik").</summary>
    public static void Duck(float level = 0.35f, float seconds = 1.6f)
    {
        if (current == null) return;
        current.duckTo = Time.unscaledTime < current.duckUntil ? Mathf.Min(current.duckTo, level) : level;
        current.duckUntil = Mathf.Max(current.duckUntil, Time.unscaledTime + seconds);
    }

    public static float BusVolume(Bus bus)
    {
        switch (bus)
        {
            case Bus.Ambient: return EcoAudio.AmbientVolume;
            case Bus.Interface: return EcoAudio.InterfaceVolume;
            case Bus.Music: return EcoAudio.MusicVolume;
            default: return EcoAudio.EffectsVolume;
        }
    }

    // ------------------------------------------------------------------ cues

    private static Cue Find(string id)
    {
        Cue cue;
        if (!cues.TryGetValue(id, out cue)) { cue = new Cue(); cues[id] = cue; }
        return cue;
    }

    private static AudioClip[] Clips(string id, Cue cue)
    {
        if (cue.clips != null) return cue.clips;
        cue.clips = Resources.LoadAll<AudioClip>("EcoAudio/" + id);
        if (cue.clips.Length == 0 && cue.fallback != null) cue.clips = new[] { cue.fallback() };
        return cue.clips;
    }

    // Never the same recording twice in a row.
    private static AudioClip Next(Cue cue)
    {
        int n = cue.clips.Length;
        int i = n == 1 ? 0 : cue.lastClip < 0 ? Random.Range(0, n) : (cue.lastClip + 1 + Random.Range(0, n - 1)) % n;
        cue.lastClip = i;
        return cue.clips[i];
    }

    // ------------------------------------------------------------------ one-shots

    private bool Begin(string id, Vector3 position, bool placed, float volume, float pitch)
    {
        var cue = Find(id);
        if (volume <= 0f || Time.unscaledTime < cue.readyAt || Clips(id, cue).Length == 0) return false;
        bool paused = PlayerController.Paused;
        if (paused && cue.bus != Bus.Interface && !cue.whilePaused) return false;
        if (placed && (position - ears.position).sqrMagnitude > cue.range * cue.range) return false;

        Voice free = null, weakest = null, oldestSame = null; int same = 0;
        foreach (var v in voices)
        {
            if (!Busy(v)) { if (free == null) free = v; continue; }
            if (v.cue == cue) { same++; if (oldestSame == null || v.startedAt < oldestSame.startedAt) oldestSame = v; }
            if (v.cue.priority < cue.priority && (weakest == null || v.cue.priority < weakest.cue.priority
                || (v.cue.priority == weakest.cue.priority && v.startedAt < weakest.startedAt))) weakest = v;
        }
        var voice = same >= cue.maxVoices ? oldestSame : free ?? weakest;
        if (voice == null) return false;

        var s = voice.source;
        s.Stop();
        voice.cue = cue; voice.gain = volume * cue.volume; voice.startedAt = Time.unscaledTime; voice.held = false;
        s.clip = Next(cue);
        s.pitch = Mathf.Max(0.05f, pitch * (1f + Random.Range(-cue.pitchSpread, cue.pitchSpread)));
        Place(s, cue, position, placed);
        s.volume = Mathf.Clamp01(voice.gain * BusVolume(cue.bus));
        s.Play();
        cue.readyAt = Time.unscaledTime + cue.minGap;
        return true;
    }

    private static bool Busy(Voice v) => v.cue != null && (v.held || v.source.isPlaying);

    private static void Place(AudioSource s, Cue cue, Vector3 position, bool placed)
    {
        s.spatialBlend = placed ? 1f : 0f;
        s.minDistance = 4f; s.maxDistance = cue.range;
        s.transform.position = position;
    }

    private AudioSource NewSource(string label)
    {
        var go = new GameObject(label);
        go.transform.SetParent(transform, false);
        var s = go.AddComponent<AudioSource>();
        s.playOnAwake = false; s.dopplerLevel = 0f; s.rolloffMode = AudioRolloffMode.Linear; s.spread = 60f;
        return s;
    }

    // ------------------------------------------------------------------ loops

    private void KeepLoop(string id, (string, int) key, Vector3 position, float volume, float pitch)
    {
        LoopVoice loop;
        if (!loops.TryGetValue(key, out loop))
        {
            var cue = Find(id);
            if (Clips(id, cue).Length == 0 || (position - ears.position).sqrMagnitude > cue.range * cue.range) return;
            int same = 0;
            foreach (var other in loops.Values) if (other.cue == cue) same++;
            if (same >= cue.maxVoices) return;
            loop = new LoopVoice { cue = cue, source = NewSource("Loop " + id) };
            loop.source.clip = Next(cue); loop.source.loop = true; loop.source.volume = 0f;
            loop.source.time = Random.Range(0f, loop.source.clip.length * 0.9f); // neighbours must not run in step
            loops[key] = loop;
            loop.source.Play();
        }
        loop.frame = Time.frameCount; loop.target = volume * loop.cue.volume;
        loop.source.pitch = Mathf.Max(0.05f, pitch);
        Place(loop.source, loop.cue, position, true);
    }

    // ------------------------------------------------------------------ frame

    private void LateUpdate()
    {
        if (Time.unscaledTime >= nextScan) Scan();
        Follow();
        bool paused = PlayerController.Paused;
        duck = Mathf.MoveTowards(duck, Time.unscaledTime < duckUntil ? duckTo : 1f, Time.unscaledDeltaTime * (Time.unscaledTime < duckUntil ? 6f : 0.8f));
        foreach (var v in voices)
        {
            if (v.cue == null) continue;
            bool world = v.cue.bus != Bus.Interface && !v.cue.whilePaused;
            if (paused && world && !v.held && v.source.isPlaying) { v.source.Pause(); v.held = true; }
            else if (!paused && v.held) { v.source.UnPause(); v.held = false; }
            v.source.volume = Mathf.Clamp01(v.gain * BusVolume(v.cue.bus) * (v.cue.bus == Bus.Ambient || v.cue.bus == Bus.Music ? duck : 1f));
        }
        dead.Clear();
        foreach (var pair in loops)
        {
            var loop = pair.Value;
            bool wanted = !paused && Time.frameCount - loop.frame <= 1
                && (loop.source.transform.position - ears.position).sqrMagnitude <= loop.cue.range * loop.cue.range * 1.2f;
            loop.gain = Mathf.MoveTowards(loop.gain, wanted ? loop.target : 0f, Time.unscaledDeltaTime * 4f);
            loop.source.volume = Mathf.Clamp01(loop.gain * BusVolume(loop.cue.bus) * (loop.cue.bus == Bus.Ambient || loop.cue.bus == Bus.Music ? duck : 1f));
            if (!wanted && loop.gain <= 0f) dead.Add(pair.Key);
        }
        foreach (var key in dead) { Destroy(loops[key].source.gameObject); loops.Remove(key); }
    }

    // The isometric camera stands far from what it shows, so the world is heard from the player instead of from the
    // lens. The listener keeps the camera's heading: what is on the right of the screen is heard on the right.
    private void Follow()
    {
        if (view == null) view = Camera.main;
        Vector3 at = player != null ? player.transform.position + Vector3.up * 1.4f : view != null ? view.transform.position : Vector3.zero;
        Vector3 ahead = view != null ? view.transform.forward : Vector3.forward;
        ahead.y = 0f;
        if (ahead.sqrMagnitude < 0.001f && view != null) { ahead = view.transform.up; ahead.y = 0f; }
        ears.SetPositionAndRotation(at, ahead.sqrMagnitude > 0.001f ? Quaternion.LookRotation(ahead) : Quaternion.identity);
    }

    private void Scan()
    {
        nextScan = Time.unscaledTime + 0.5f;
        if (player == null) player = FindFirstObjectByType<PlayerController>();
        // Playable scenes built without the audio object (both tutorials) get one here.
        if (player != null && FindFirstObjectByType<EcoAudio>() == null) new GameObject("Eco Audio").AddComponent<EcoAudio>();
        foreach (var other in FindObjectsByType<AudioListener>(FindObjectsSortMode.None)) if (other != listener) other.enabled = false;
        listener.enabled = true;
    }
}
