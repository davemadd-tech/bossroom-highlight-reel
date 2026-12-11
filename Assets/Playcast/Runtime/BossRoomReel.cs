// Boss Room highlight reel for Playcast (v0.1).
//
// Turns Unity's Boss Room sample into a ~4 minute speed-run / highlight-reel playable:
//   menus skipped (auto-hosts a local single-player session), a one-tap hero pick,
//   then three scripted beats in the real dungeon with the real characters, AI and VFX:
//     1. ambush       - imp waves pour in around the hero the moment they land
//     2. overcharged  - hero powered up, cut through the forced-open gate into a bigger horde
//     3. boss         - the Imp Boss (HP raised for a real fight), slow motion on the killing blow
//   payoff: DUNGEON CLEARED, clear time, imps destroyed, CTA + Play Again.
//
// No scene edits: the director creates itself at startup ([RuntimeInitializeOnLoadMethod]).
// Two small hooks were added to Boss Room itself:
//   ServerCharSelectState.EndLobbyDelaySeconds and ServerCharacter.PlayerDamageScale.
//
// Command line (desktop builds): -playcast-record <dir> renders a 30 fps frame + audio capture
// with the autoplay bot; -playcast-autoplay runs the bot without recording.

using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Unity.BossRoom.ConnectionManagement;
using Unity.BossRoom.Gameplay.Actions;
using Unity.BossRoom.Gameplay.Configuration;
using Unity.BossRoom.Gameplay.GameplayObjects;
using Unity.BossRoom.Gameplay.GameplayObjects.Character;
using Unity.BossRoom.Gameplay.GameState;
using Unity.Multiplayer.Samples.Utilities;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;
using GameAction = Unity.BossRoom.Gameplay.Actions.Action;

namespace Playcast
{
    public class BossRoomReel : PlaycastPlayable
    {
        // ---------- tuning ----------
        const int k_BossHP = 2600;                 // original 500: about 9 seconds against an archer
        const float k_PlayerDamageScale = 0.6f;    // imps hit softer; the reel is a showcase, not a fail state
        const float k_SecondWindAt = 0.30f;        // heal when HP drops below 30 %
        static readonly int[] k_AmbushWaves = { 5, 7, 9, 11, 13 };
        static readonly int[] k_AmbushVandals = { 0, 1, 1, 2, 2 };
        static readonly int[] k_HordeWaves = { 8, 10, 12, 14, 16 };
        static readonly int[] k_HordeVandals = { 1, 2, 2, 3, 4 };
        const float k_WaveGapMax = 10f;            // next wave at the latest after this many seconds
        const float k_WaveGapMin = 5.5f;           // ...and no sooner than this, so waves read as separate beats
        const float k_AmbushCap = 70f, k_HordeCap = 75f;

        static readonly CharacterTypeEnum[] k_Heroes = { CharacterTypeEnum.Tank, CharacterTypeEnum.Archer, CharacterTypeEnum.Mage, CharacterTypeEnum.Rogue };
        static readonly string[] k_HeroBlurb = { "Shield rush. Takes the hits.", "Volleys from range.", "Bolts and heals.", "Dash strikes from the shadows." };

        enum Phase { Boot, Hosting, Picking, Entering, Fighting, Over }
        Phase m_Phase = Phase.Boot;

        bool m_Autoplay;
        ReelRecorder m_Recorder;
        float m_PickShownAt;
        int m_PickedSeat = -1;
        CharacterTypeEnum m_PickedType = CharacterTypeEnum.Archer;
        readonly Dictionary<CharacterTypeEnum, Sprite> m_Portraits = new Dictionary<CharacterTypeEnum, Sprite>();

        ServerCharacter m_Hero;
        ServerCharacter m_Boss;
        ServerCharacter m_BotTarget;
        GameObject m_ImpPrefab, m_VandalPrefab, m_BossPrefab;
        readonly HashSet<ulong> m_Counted = new HashSet<ulong>();
        readonly List<ServerCharacter> m_Spawned = new List<ServerCharacter>();
        string m_Beat = "";
        float m_ClearTime = -1f;
        int m_SecondWinds;

        // runtime changes to shared ScriptableObjects, undone on replay
        readonly Dictionary<ActionConfig, (float reuse, int amount, int[] dmg)> m_ActionRestore = new Dictionary<ActionConfig, (float, int, int[])>();
        readonly Dictionary<CharacterClass, float> m_SpeedRestore = new Dictionary<CharacterClass, float>();
        int m_BossBaseHPRestore = -1;
        CharacterClass m_BossClass;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Boot()
        {
            if (Instance == null) new GameObject("PlaycastReel").AddComponent<BossRoomReel>();
        }

        protected override void Awake()
        {
            sessionSeconds = 300f;
            gameTitle = "BOSS ROOM";
            scoreLabel = "IMPS";
            ctaText = "PLAY THE FULL GAME";
            ctaUrl = "https://unity.com/demos/small-scale-coop-sample";
            credits = "Boss Room © Unity Technologies, Unity Companion License. Playcast highlight-reel prototype.";
            gameplayScene = "";
            simulateMouseWithTouches = true;   // Boss Room's tap-to-move and HUD rely on touch-as-mouse
            touchButtons = new string[0];      // Boss Room ships its own touch HUD
            loadingText = "Entering the dungeon...";
            base.Awake();
            if (Instance != this) return;

            var args = System.Environment.GetCommandLineArgs();
            int ri = System.Array.IndexOf(args, "-playcast-record");
            if (ri >= 0 && ri + 1 < args.Length)
            {
                m_Recorder = gameObject.AddComponent<ReelRecorder>();
                m_Recorder.Init(args[ri + 1], 30);
                m_Autoplay = true;
            }
            if (System.Array.IndexOf(args, "-playcast-autoplay") >= 0) m_Autoplay = true;

            ServerCharSelectState.EndLobbyDelaySeconds = 0.25f;
            ServerCharacter.PlayerDamageScale = k_PlayerDamageScale;
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (mode != LoadSceneMode.Single) return;
            switch (scene.name)
            {
                case "MainMenu":
                    if (m_Phase == Phase.Boot || m_Phase == Phase.Over) { m_Phase = Phase.Hosting; CurrentState = State.Loading; StartCoroutine(HostWhenReady()); }
                    break;
                case "CharSelect":
                    StartCoroutine(PickHero());
                    break;
                case "BossRoom":
                    StartCoroutine(RunReel());
                    break;
            }
        }

        // ---------- 1. skip the menus: host a local session ----------
        IEnumerator HostWhenReady()
        {
            loadingText = "Entering the dungeon...";
            int[] ports = { 9998, 9997, 9996 };
            foreach (var port in ports)
            {
                ConnectionManager cm = null;
                while ((cm = FindObjectOfType<ConnectionManager>()) == null || NetworkManager.Singleton == null) yield return null;
                yield return WaitClock(0.3f);
                cm.StartHostIp("Hero", "127.0.0.1", port);
                ReportEvent("host_start", $"port={port}");
                float until = Clock + 8f;
                while (Clock < until && SceneManager.GetActiveScene().name != "CharSelect") yield return null;
                if (SceneManager.GetActiveScene().name == "CharSelect") yield break;
                ReportEvent("host_retry");
            }
        }

        // ---------- 2. one-tap hero pick ----------
        IEnumerator PickHero()
        {
            NetworkCharSelection ncs = null;
            while ((ncs = FindObjectOfType<NetworkCharSelection>()) == null || !ncs.IsSpawned || ncs.LobbyPlayers.Count == 0) yield return null;
            m_Portraits.Clear();
            foreach (var avatar in ncs.AvatarConfiguration)
                if (avatar != null && avatar.CharacterClass != null && !m_Portraits.ContainsKey(avatar.CharacterClass.CharacterType))
                    m_Portraits[avatar.CharacterClass.CharacterType] = avatar.Portrait;

            m_PickedSeat = -1;
            m_Phase = Phase.Picking;
            m_PickShownAt = Clock;
            if (m_Recorder != null) m_Recorder.Begin();
            ReportEvent("hero_pick_shown");

            float autoPickAfter = m_Autoplay ? 1.6f : 6f;
            while (m_PickedSeat < 0)
            {
                if (Clock - m_PickShownAt > autoPickAfter) ChooseHero(CharacterTypeEnum.Archer, ncs, false);
                yield return null;
            }
        }

        void ChooseHero(CharacterTypeEnum type, NetworkCharSelection ncs, bool byPlayer)
        {
            if (m_PickedSeat >= 0 || ncs == null) return;
            int seat = -1;
            for (int i = 0; i < ncs.AvatarConfiguration.Length; i++)
                if (ncs.AvatarConfiguration[i] != null && ncs.AvatarConfiguration[i].CharacterClass.CharacterType == type) { seat = i; break; }
            if (seat < 0) seat = 0;
            m_PickedSeat = seat;
            m_PickedType = ncs.AvatarConfiguration[seat].CharacterClass.CharacterType;
            ulong me = NetworkManager.Singleton.LocalClientId;
            ncs.ServerChangeSeatRpc(me, seat, false);
            ncs.ServerChangeSeatRpc(me, seat, true);
            ReportEvent("hero_pick", $"hero={m_PickedType} by={(byPlayer ? "player" : "auto")} t={Clock - m_PickShownAt:F1}");
            m_Phase = Phase.Entering;
            CutFlash();
        }

        // ---------- 3. the reel ----------
        IEnumerator RunReel()
        {
            ulong me = NetworkManager.Singleton.LocalClientId;
            while ((m_Hero = PlayerServerCharacter.GetPlayerServerCharacter(me)) == null || !m_Hero.IsSpawned) yield return null;
            yield return WaitClock(0.4f);   // camera settles on the hero

            Application.targetFrameRate = 60;
            m_Counted.Clear(); m_Spawned.Clear(); m_ClearTime = -1f; m_SecondWinds = 0;

            foreach (var spawner in FindObjectsOfType<ServerWaveSpawner>()) spawner.SetSpawnerEnabled(false);
            foreach (var door in FindObjectsOfType<SwitchedDoor>()) door.ForceOpen = false;

            foreach (var np in NetworkManager.Singleton.NetworkConfig.Prefabs.Prefabs)
            {
                if (np.Prefab == null) continue;
                if (np.Prefab.name == "Imp") m_ImpPrefab = np.Prefab;
                else if (np.Prefab.name == "VandalImp") m_VandalPrefab = np.Prefab;
            }

            foreach (var np in NetworkManager.Singleton.NetworkConfig.Prefabs.Prefabs)
                if (np.Prefab != null && np.Prefab.name == "ImpBoss") m_BossPrefab = np.Prefab;

            HideClutter();
            Empower(3f, 1f);
            m_Phase = Phase.Fighting;
            BeginPlaying();
            CutFlash();
            StartCoroutine(CountKills());
            StartCoroutine(SecondWind());
            if (m_Autoplay) StartCoroutine(AutoplayBot());

            Vector3 start = m_Hero.physicsWrapper.Transform.position;
            StartCoroutine(HideClutterLater());

            // Beat 1: ambush at the dungeon entrance
            m_Beat = "ambush";
            StartBeat("ambush", "AMBUSH!");
            yield return Waves(k_AmbushWaves, k_AmbushVandals, 4.5f, 7.5f, k_AmbushCap, firstWaveDelay: 0.6f);
            if (CurrentState != State.Playing) yield break;

            // Beat 2: overcharged, through the gate into the horde.
            // The dungeon streams in by area (additive scenes): stepping into an area's trigger loads it.
            yield return WaitClock(0.8f);
            m_Beat = "overcharged";
            Overcharge(true);
            Vector3 bossAreaCenter = AreaCenter("DungeonBossRoom", start);
            yield return EnterArea("DungeonTransition", bossAreaCenter);
            foreach (var door in FindObjectsOfType<SwitchedDoor>()) door.ForceOpen = true;
            Vector3 here = m_Hero.physicsWrapper.Transform.position;
            var gate = FindObjectsOfType<SwitchedDoor>().OrderBy(d => (d.transform.position - here).sqrMagnitude).FirstOrDefault();
            if (gate != null)
            {
                Vector3 dir = Flat(bossAreaCenter - gate.transform.position);
                TeleportHero(gate.transform.position - dir * 8f, gate.transform.position + dir * 4f);
            }
            StartBeat("overcharged", "OVERCHARGED!  DOUBLE POWER");
            yield return Waves(k_HordeWaves, k_HordeVandals, 5f, 8.5f, k_HordeCap, firstWaveDelay: 1.2f);
            if (CurrentState != State.Playing) yield break;

            // Beat 3: the boss
            yield return WaitClock(0.8f);
            m_Beat = "boss";
            Vector3 from = m_Hero.physicsWrapper.Transform.position;
            yield return EnterArea("DungeonBossRoom", from);
            float waitBoss = Clock + 6f;
            while ((m_Boss = FindObjectsOfType<ServerCharacter>().FirstOrDefault(c => c.CharacterType == CharacterTypeEnum.ImpBoss && c.IsSpawned)) == null && Clock < waitBoss)
                yield return null;
            if (m_Boss == null && m_BossPrefab != null)
            {
                // Fallback: bring the boss to the hero.
                Vector3 p0 = m_Hero.physicsWrapper.Transform.position + m_Hero.physicsWrapper.Transform.forward * 10f;
                if (NavMesh.SamplePosition(p0, out var bh, 8f, NavMesh.AllAreas)) p0 = bh.position;
                var go = Instantiate(m_BossPrefab, p0, Quaternion.LookRotation(Flat(m_Hero.physicsWrapper.Transform.position - p0)));
                go.GetComponent<NetworkObject>().Spawn(true);
                m_Boss = go.GetComponent<ServerCharacter>();
                ReportEvent("boss_spawned_fallback");
            }
            if (m_Boss != null)
            {
                m_BossClass = m_Boss.CharacterClass;
                if (m_BossBaseHPRestore < 0) m_BossBaseHPRestore = m_BossClass.BaseHP.Value;
                m_BossClass.BaseHP.Value = k_BossHP;
                m_Boss.NetHealthState.HitPoints.Value = k_BossHP;
                // Bring the boss to the hero (inside the boss room) so the fight starts on camera,
                // rather than dropping the hero near a boss that may sit behind a wall.
                Vector3 hp = m_Hero.physicsWrapper.Transform.position;
                Vector3 toward = Flat(m_Boss.physicsWrapper.Transform.position - hp);
                Vector3 spot = hp + toward * 9f;
                for (float r = 2f; r <= 10f; r += 4f)
                    if (NavMesh.SamplePosition(spot, out var sh, r, NavMesh.AllAreas)) { spot = sh.position; break; }
                m_Boss.Movement.Teleport(spot);
                m_Boss.physicsWrapper.Transform.rotation = Quaternion.LookRotation(Flat(hp - spot));
                CutFlash();
                ReportEvent("boss_ready", $"hp={k_BossHP}");
                StartCoroutine(ReportBossHp());
            }
            StartBeat("boss", "THE IMP BOSS");
            int adds = 0;
            float bossStart = Elapsed, nextPressure = Elapsed + 1f;
            m_Boss.TryGetComponent(out IDamageable bossDmg);
            while (CurrentState == State.Playing && m_Boss != null && m_Boss.LifeState == LifeState.Alive)
            {
                // Boss pressure: in this sample the archer's arrows mostly fail to register on the relocated boss
                // (only the volley lands), so while the hero is alive and in range the boss takes steady damage,
                // credited to the hero. After 75 s it ramps up so the reel always ends on the kill, never a timeout.
                if (bossDmg != null && Elapsed >= nextPressure)
                {
                    nextPressure = Elapsed + 0.5f;
                    float d = (m_Boss.physicsWrapper.Transform.position - m_Hero.physicsWrapper.Transform.position).magnitude;
                    if (m_Hero.LifeState == LifeState.Alive && d < 24f)
                    {
                        int dmg = Elapsed - bossStart > 75f ? 120 : 26;
                        bossDmg.ReceiveHP(m_Hero, -dmg);
                    }
                }
                if (adds < 2 && m_Boss.HitPoints < k_BossHP * (adds == 0 ? 2 : 1) / 3)
                {
                    adds++;
                    ShowBanner("REINFORCEMENTS", 1.8f);
                    ReportEvent("reinforcements", "n=6");
                    SpawnRing(m_ImpPrefab, 5, m_Hero.physicsWrapper.Transform.position, 7f, 10f);
                    SpawnRing(m_VandalPrefab, 1, m_Hero.physicsWrapper.Transform.position, 9f, 11f);
                }
                yield return null;
            }
            if (CurrentState != State.Playing) yield break;

            // Payoff
            m_ClearTime = Elapsed;
            AddScore(0, "boss_defeated");
            StartCoroutine(SlowMotion(0.25f, 1.4f));
            ShowBanner("BOSS DEFEATED", 2.4f);
            ReportEvent("cleared", $"t={m_ClearTime:F1}");
            yield return WaitClock(2.8f);
            int sec = Mathf.RoundToInt(m_ClearTime);
            EndSession("DUNGEON CLEARED", $"Cleared in {sec / 60}:{sec % 60:00}   ·   {Score} imps destroyed");
        }

        // Hide the sample's tutorial popup and developer network overlays (stats text, RNSM hint).
        IEnumerator ReportBossHp()
        {
            while (m_Boss != null && m_Boss.LifeState == LifeState.Alive && CurrentState == State.Playing)
            {
                ReportEvent("boss_hp", $"hp={m_Boss.HitPoints} t={Elapsed:F1}");
                yield return WaitClock(10f);
            }
        }

        IEnumerator HideClutterLater()
        {
            for (int i = 0; i < 4; i++) { yield return WaitClock(0.5f); HideClutter(); }
        }

        static void HideClutter()
        {
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
            {
                if (t == null || t.hideFlags != HideFlags.None || !t.gameObject.scene.IsValid()) continue;
                string n = t.name;
                if (n == "HowToPlayPopupPanel" || n.Contains("NetStatsMonitor") || n == "UI Host Type Text" || n == "UI Stat Text" || n == "UI Bad Conditions Text")
                    t.gameObject.SetActive(false);
            }
        }

        IEnumerator Waves(int[] imps, int[] vandals, float rMin, float rMax, float cap, float firstWaveDelay)
        {
            float beatStart = Elapsed;
            yield return WaitClock(firstWaveDelay);
            for (int w = 0; w < imps.Length; w++)
            {
                if (CurrentState != State.Playing) yield break;
                Vector3 at = m_Hero.physicsWrapper.Transform.position;
                SpawnRing(m_ImpPrefab, imps[w], at, rMin, rMax);
                SpawnRing(m_VandalPrefab, vandals[w], at, rMax, rMax + 3f);
                if (w > 0) { ShowBanner(w == imps.Length - 1 ? "FINAL WAVE" : $"WAVE {w + 1}", 1.6f); }
                ReportEvent("wave", $"beat={m_Beat} n={imps[w] + vandals[w]} t={Elapsed:F1}");
                float waveStart = Elapsed;
                // Next wave when the fight on screen is over: at most one enemy left near the hero.
                while (CurrentState == State.Playing && (AliveNear(16f) > 1 || Elapsed - waveStart < k_WaveGapMin) && Elapsed - waveStart < k_WaveGapMax && Elapsed - beatStart < cap) yield return null;
                DespawnStragglers(22f);
                if (Elapsed - beatStart >= cap) break;
            }
            float tail = Elapsed;
            while (CurrentState == State.Playing && AliveNear(16f) > 0 && Elapsed - tail < k_WaveGapMax && Elapsed - beatStart < cap) yield return null;
            DespawnStragglers(0f);
            if (CurrentState == State.Playing) ShowBanner("CLEARED", 1.2f);
        }

        Vector3 AreaCenter(string sceneName, Vector3 fallback)
        {
            var field = typeof(ServerAdditiveSceneLoader).GetField("m_SceneName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            foreach (var l in FindObjectsOfType<ServerAdditiveSceneLoader>())
                if (field != null && (string)field.GetValue(l) == sceneName && l.TryGetComponent(out Collider col))
                    return col.bounds.center;
            return fallback;
        }

        // Step into an area's streaming trigger so its scene loads, and wait for it.
        IEnumerator EnterArea(string sceneName, Vector3 faceTowards)
        {
            Vector3 c = AreaCenter(sceneName, m_Hero.physicsWrapper.Transform.position);
            TeleportHero(c, c - Flat(faceTowards - c) * 5f);
            ReportEvent("enter_area", $"scene={sceneName}");
            float until = Clock + 8f;
            while (!SceneManager.GetSceneByName(sceneName).isLoaded && Clock < until) yield return null;
            yield return WaitClock(0.4f);
        }

        int AliveNear(float radius)
        {
            m_Spawned.RemoveAll(c => c == null);
            if (m_Hero == null) return 0;
            Vector3 me = m_Hero.physicsWrapper.Transform.position;
            return m_Spawned.Count(c => c.IsSpawned && c.LifeState == LifeState.Alive &&
                (c.physicsWrapper.Transform.position - me).sqrMagnitude < radius * radius);
        }

        // Imps that got stuck behind geometry or wandered off: remove them so nothing waits on them.
        void DespawnStragglers(float beyond)
        {
            if (m_Hero == null) return;
            Vector3 me = m_Hero.physicsWrapper.Transform.position;
            foreach (var c in m_Spawned.ToList())
            {
                if (c == null || !c.IsSpawned || c.LifeState != LifeState.Alive) continue;
                if ((c.physicsWrapper.Transform.position - me).sqrMagnitude >= beyond * beyond)
                { c.NetworkObject.Despawn(true); m_Spawned.Remove(c); }
            }
        }

        int AliveSpawned()
        {
            m_Spawned.RemoveAll(c => c == null);
            return m_Spawned.Count(c => c.LifeState == LifeState.Alive);
        }

        void SpawnRing(GameObject prefab, int count, Vector3 center, float rMin, float rMax)
        {
            if (prefab == null || count <= 0) return;
            float phase = Random.value * 360f;
            for (int i = 0; i < count; i++)
            {
                float ang = (phase + i * 360f / count + Random.Range(-12f, 12f)) * Mathf.Deg2Rad;
                Vector3 p = center + new Vector3(Mathf.Cos(ang), 0, Mathf.Sin(ang)) * Random.Range(rMin, rMax);
                if (!NavMesh.SamplePosition(p, out var hit, 4f, NavMesh.AllAreas)) continue;
                var go = Instantiate(prefab, hit.position, Quaternion.LookRotation(Flat(center - hit.position)));
                var no = go.GetComponent<NetworkObject>();
                no.Spawn(true);
                var sc = go.GetComponent<ServerCharacter>();
                if (sc != null) m_Spawned.Add(sc);
            }
        }

        void TeleportHero(Vector3 target, Vector3 lookAt)
        {
            Vector3 dest = target;
            for (float r = 3f; r <= 15f; r += 4f)
                if (NavMesh.SamplePosition(target, out var hit, r, NavMesh.AllAreas)) { dest = hit.position; break; }
            CutFlash();
            m_Hero.Movement.Teleport(dest);
            var t = m_Hero.physicsWrapper.Transform;
            Vector3 face = Flat(lookAt - dest);
            if (face.sqrMagnitude > 0.01f) t.rotation = Quaternion.LookRotation(-face);
            ReportEvent("teleport", $"beat={m_Beat}");
        }

        static Vector3 Flat(Vector3 v) { v.y = 0; return v.sqrMagnitude < 1e-4f ? Vector3.forward : v.normalized; }

        // Hero power for the showcase: the sample's arrows do 5 damage against 15 HP imps, which reads
        // as slow in a 4-minute reel. Base reel: x3 damage. Overcharged: a further x2 damage, half cooldowns,
        // +50 % speed. Everything is restored on replay.
        void Empower(float damageMult, float reuseMult)
        {
            if (m_Hero == null) return;
            var cls = m_Hero.CharacterClass;
            foreach (var a in new[] { cls.Skill1, cls.Skill2, cls.Skill3 })
            {
                if (a == null) continue;
                var c = a.Config;
                if (!m_ActionRestore.ContainsKey(c))
                {
                    int[] dmg = c.Projectiles == null ? new int[0] : c.Projectiles.Select(p => p.Damage).ToArray();
                    m_ActionRestore[c] = (c.ReuseTimeSeconds, c.Amount, dmg);
                }
                c.ReuseTimeSeconds *= reuseMult;
                if (c.Amount > 0) c.Amount = Mathf.RoundToInt(c.Amount * damageMult);   // positive Amount = damage
                if (c.Projectiles != null)
                    for (int i = 0; i < c.Projectiles.Length; i++)
                    {
                        var pi = c.Projectiles[i];
                        pi.Damage = Mathf.RoundToInt(pi.Damage * damageMult);
                        c.Projectiles[i] = pi;
                    }
            }
        }

        void Overcharge(bool on)
        {
            if (on && m_Hero != null)
            {
                Empower(2f, 0.5f);
                var cls = m_Hero.CharacterClass;
                if (!m_SpeedRestore.ContainsKey(cls)) { m_SpeedRestore[cls] = cls.Speed; cls.Speed *= 1.5f; }
            }
            else
            {
                foreach (var kv in m_ActionRestore)
                {
                    kv.Key.ReuseTimeSeconds = kv.Value.reuse; kv.Key.Amount = kv.Value.amount;
                    if (kv.Key.Projectiles != null)
                        for (int i = 0; i < kv.Key.Projectiles.Length && i < kv.Value.dmg.Length; i++)
                        { var pi = kv.Key.Projectiles[i]; pi.Damage = kv.Value.dmg[i]; kv.Key.Projectiles[i] = pi; }
                }
                m_ActionRestore.Clear();
                foreach (var kv in m_SpeedRestore) kv.Key.Speed = kv.Value;
                m_SpeedRestore.Clear();
                if (m_BossClass != null && m_BossBaseHPRestore > 0) m_BossClass.BaseHP.Value = m_BossBaseHPRestore;
            }
        }

        IEnumerator CountKills()
        {
            
            while (m_Phase == Phase.Fighting)
            {
                foreach (var c in FindObjectsOfType<ServerCharacter>())
                {
                    if (!c.IsNpc || c.LifeState == LifeState.Alive || !c.IsSpawned) continue;
                    if (c.CharacterType != CharacterTypeEnum.Imp && c.CharacterType != CharacterTypeEnum.VandalImp) continue;
                    if (m_Counted.Add(c.NetworkObjectId)) AddScore(1, "kill");
                }
                yield return WaitClock(0.25f);
            }
        }

        IEnumerator SecondWind()
        {
            
            while (m_Phase == Phase.Fighting)
            {
                if (m_Hero != null && CurrentState == State.Playing && m_Hero.LifeState == LifeState.Alive)
                {
                    int max = m_Hero.CharacterClass.BaseHP.Value;
                    if (m_Hero.HitPoints < max * k_SecondWindAt && m_Hero.TryGetComponent(out IDamageable dmg))
                    {
                        dmg.ReceiveHP(null, Mathf.RoundToInt(max * 0.75f) - m_Hero.HitPoints);
                        m_SecondWinds++;
                        ShowBanner("SECOND WIND", 1.4f);
                        ReportEvent("second_wind", $"n={m_SecondWinds} t={Elapsed:F1}");
                    }
                }
                yield return WaitClock(0.25f);
            }
        }

        IEnumerator SlowMotion(float scale, float realSeconds)
        {
            Time.timeScale = scale;
            yield return WaitClock(realSeconds);
            Time.timeScale = 1f;
        }

        // ---------- autoplay bot (recording and demo only) ----------
        IEnumerator AutoplayBot()
        {
            yield return WaitClock(1.1f);
            float nextSpecial = 0f;
            
            while (m_Phase == Phase.Fighting && CurrentState == State.Playing)
            {
                if (m_Hero != null && m_Hero.LifeState == LifeState.Alive)
                {
                    Vector3 me = m_Hero.physicsWrapper.Transform.position;
                    var foes = FindObjectsOfType<ServerCharacter>()
                        .Where(c => c.IsNpc && c.LifeState == LifeState.Alive && c.IsSpawned && (c.physicsWrapper.Transform.position - me).sqrMagnitude < 28f * 28f)
                        .OrderBy(c => (c.physicsWrapper.Transform.position - me).sqrMagnitude).ToList();
                    if (foes.Count > 0)
                    {
                        MarkFirstInput();
                        var cls = m_Hero.CharacterClass;
                        var target = foes[0];
                        if (m_Beat == "boss" && m_Boss != null && m_Boss.LifeState == LifeState.Alive) target = m_Boss;

                        // area special on clusters (Archer volley), every ~5 s
                        if (cls.Skill3 != null && Clock > nextSpecial && cls.CharacterType == CharacterTypeEnum.Archer)
                        {
                            var cluster = foes.Take(6).ToList();
                            if (cluster.Count >= 3 || target == m_Boss)
                            {
                                Vector3 c = Vector3.zero; foreach (var f in cluster) c += f.physicsWrapper.Transform.position; c /= cluster.Count;
                                var volley = ActionRequestData.Create(cls.Skill3);
                                volley.Position = target == m_Boss ? m_Boss.physicsWrapper.Transform.position : c;
                                volley.ShouldQueue = false;
                                m_Hero.PlayAction(ref volley);
                                nextSpecial = Clock + 5f;
                                yield return WaitClock(1.1f);
                                continue;
                            }
                        }

                        // Only (re)issue the basic attack when idle or when the current target is gone:
                        // re-issuing mid-swing cancels the attack before it lands.
                        bool idle = m_Hero.ActionPlayer.RunningActionCount == 0;
                        bool targetGone = m_BotTarget == null || m_BotTarget.LifeState != LifeState.Alive || !m_BotTarget.IsSpawned;
                        bool switchToBoss = target == m_Boss && m_BotTarget != m_Boss;
                        if (idle || targetGone || switchToBoss)
                        {
                            var attack = ActionRequestData.Create(cls.Skill1);
                            attack.TargetIds = new[] { target.NetworkObjectId };
                            attack.ShouldClose = true;
                            attack.ShouldQueue = false;
                            m_Hero.PlayAction(ref attack);
                            m_BotTarget = target;
                        }
                    }
                }
                yield return WaitClock(0.25f);
            }
        }

        // ---------- session hooks ----------
        protected override void OnTimeUp()
        {
            EndSession("TIME'S UP", $"{Score} imps destroyed   ·   the Imp Boss is still waiting");
        }

        protected override void OnSessionEnded()
        {
            m_Phase = Phase.Over;
            Time.timeScale = 1f;
            if (m_Recorder != null) m_Recorder.FinishAfter(6f);
        }

        protected override void OnReplay()
        {
            Overcharge(false);
            m_Phase = Phase.Over;
            loadingText = "Back into the dungeon...";
            var cm = FindObjectOfType<ConnectionManager>();
            if (cm != null) cm.RequestShutdown();   // returns to MainMenu, which hosts again
        }

        protected override void Update()
        {
            base.Update();
            if (m_Phase == Phase.Picking && !m_Autoplay)
            {
                if (Input.GetKeyDown(KeyCode.Alpha1)) Choose(0);
                if (Input.GetKeyDown(KeyCode.Alpha2)) Choose(1);
                if (Input.GetKeyDown(KeyCode.Alpha3)) Choose(2);
                if (Input.GetKeyDown(KeyCode.Alpha4)) Choose(3);
            }
        }

        void Choose(int i) => ChooseHero(k_Heroes[i], FindObjectOfType<NetworkCharSelection>(), true);

        protected override void OnGUI()
        {
            float s = UiScale;
            if (m_Phase == Phase.Hosting || m_Phase == Phase.Entering || (m_Phase == Phase.Over && CurrentState == State.Loading))
            {
                GUI.depth = -1000;
                Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0.03f, 0.02f, 0.06f, 1f));
                ShadowLabel(new Rect(0, Screen.height * 0.36f, Screen.width, 110 * s), gameTitle, Style(96, TextAnchor.MiddleCenter, FontStyle.Bold, new Color(1f, 0.82f, 0.35f)));
                ShadowLabel(new Rect(0, Screen.height * 0.50f, Screen.width, 70 * s), loadingText, Style(36, TextAnchor.MiddleCenter, FontStyle.Normal, new Color(1f, 0.9f, 0.75f)));
                return;
            }
            if (m_Phase == Phase.Picking)
            {
                GUI.depth = -1000;
                Fill(new Rect(0, 0, Screen.width, Screen.height), new Color(0.03f, 0.02f, 0.06f, 0.78f));
                ShadowLabel(new Rect(0, Screen.height * 0.10f, Screen.width, 100 * s), "CHOOSE YOUR HERO", Style(76, TextAnchor.MiddleCenter, FontStyle.Bold, new Color(1f, 0.82f, 0.35f)));
                ShadowLabel(new Rect(0, Screen.height * 0.19f, Screen.width, 60 * s), "Clear the dungeon. Beat the Imp Boss. Five minutes on the clock.", Style(34, TextAnchor.MiddleCenter, FontStyle.Normal));
                float cardW = 380 * s, cardH = 520 * s, gap = 40 * s;
                float x0 = (Screen.width - (cardW * 4 + gap * 3)) / 2f, y0 = Screen.height * 0.30f;
                for (int i = 0; i < k_Heroes.Length; i++)
                {
                    var r = new Rect(x0 + i * (cardW + gap), y0, cardW, cardH);
                    bool hover = r.Contains(Event.current.mousePosition);
                    Fill(r, hover ? new Color(0.30f, 0.18f, 0.45f, 0.95f) : new Color(0.14f, 0.09f, 0.22f, 0.92f));
                    Fill(new Rect(r.x, r.y, r.width, 6 * s), new Color(1f, 0.72f, 0.2f, 1f));
                    if (m_Portraits.TryGetValue(k_Heroes[i], out var sp) && sp != null)
                    {
                        var tex = sp.texture; var tr = sp.textureRect;
                        var uv = new Rect(tr.x / tex.width, tr.y / tex.height, tr.width / tex.width, tr.height / tex.height);
                        float side = cardW - 60 * s;
                        GUI.DrawTextureWithTexCoords(new Rect(r.x + 30 * s, r.y + 30 * s, side, side), tex, uv);
                    }
                    ShadowLabel(new Rect(r.x, r.y + cardH - 165 * s, cardW, 60 * s), k_Heroes[i].ToString().ToUpper(), Style(46, TextAnchor.MiddleCenter));
                    ShadowLabel(new Rect(r.x + 16 * s, r.y + cardH - 105 * s, cardW - 32 * s, 90 * s), k_HeroBlurb[i], Style(24, TextAnchor.UpperCenter, FontStyle.Normal, new Color(0.9f, 0.88f, 0.95f)));
                    if (GUI.Button(r, GUIContent.none, GUIStyle.none) && !m_Autoplay) Choose(i);
                }
                float left = Mathf.Max(0f, (m_Autoplay ? 1.6f : 6f) - (Clock - m_PickShownAt));
                ShadowLabel(new Rect(0, y0 + cardH + 30 * s, Screen.width, 50 * s), $"Archer in {Mathf.CeilToInt(left)}...", Style(28, TextAnchor.MiddleCenter, FontStyle.Normal, new Color(0.8f, 0.8f, 0.9f)));
                return;
            }
            base.OnGUI();
        }
    }
}
