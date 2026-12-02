using UnityEngine;

// GDD §6 milestones: first clean harvest, replanted tree, clean fish (rewarded by EcoDiscoveries). The neighbourhood
// child and its three care episodes were removed (GDD v5 §21 "Geri bildirim 31"); the old fields stay so saves load.
public sealed class EcoStory : MonoBehaviour
{
    public static EcoStory Current { get; private set; }
    public int completed;                       // unused: the removed care episodes
    public bool cleanHarvest, replanted, cleanFish, intro, finalConversation, requestedHint;

    private float nextScan;

    private void Awake() { Current = this; }
    private void OnDestroy() { if (Current == this) Current = null; }

    private void Update()
    {
        if (Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 1f;
        if (!requestedHint && EcoProjects.Current != null) foreach (int level in EcoProjects.Current.HintLevels) if (level > 0) requestedHint = true;
    }
}
