// ============================================================================
// TLD Radio Sync - The Long Drive Custom Radio Synchronization Mod
// ============================================================================
// Bu mod, The Long Drive'daki custom radio'nun multiplayer'da tüm oyuncular
// arasında senkronize çalışmasını sağlar.
//
// Oyunun gerçek yapısına dayalı olarak yazılmıştır:
//   - custommusicscript: Custom radio player (paths, currentSong, LoadOneSong)
//   - radioscript: Radio scripti (SS/SC AudioSource, ON durumu, SetRadio)
//   - syncScript: Multiplayer sync yöneticisi (Steam P2P, IsHost, IsConnected)
//   - mainscript: Ana script (customRadio, closestRadioToPlayer, radioChs)
//
// Oyun Photon PUN DEĞİL, Steamworks P2P (GeneszSteamP2PBase) kullanır.
// Bu mod, oyunun mevcut Send/Rec pattern'ını Harmony ile yamalayarak
// custom radio sync'i ekler.
//
// Gereksinimler:
//   - BepInEx 5.x (Mono x64)
//   - The Long Drive (Steam, multiplayer beta)
//
// Kurulum:
//   TLDRadioSync.dll dosyasını BepInEx/plugins/ klasörüne koyun.
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.Networking;

namespace TLDRadioSync
{
    // ========================================================================
    // Plugin Bilgileri
    // ========================================================================
    internal static class PluginInfo
    {
        public const string PLUGIN_GUID    = "com.tldmods.radiosync";
        public const string PLUGIN_NAME    = "TLD Radio Sync";
        public const string PLUGIN_VERSION = "1.0.0";
    }

    // ========================================================================
    // Ana Plugin Sınıfı
    // ========================================================================
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
    [BepInProcess("TheLongDrive.exe")]
    public class RadioSyncPlugin : BaseUnityPlugin
    {
        public static RadioSyncPlugin Instance { get; private set; }
        internal new static ManualLogSource Logger;

        private Harmony _harmony;

        // ── Config ──
        internal static ConfigEntry<float>   SyncIntervalSeconds;
        internal static ConfigEntry<float>   MaxDesyncToleranceSeconds;
        internal static ConfigEntry<KeyCode> ForceResyncKey;
        internal static ConfigEntry<bool>    ShowSyncUI;
        internal static ConfigEntry<bool>    DebugLogging;

        private void Awake()
        {
            Instance = this;
            Logger   = base.Logger;

            // ── Ayarlar ──
            SyncIntervalSeconds = Config.Bind(
                "Sync", "SyncInterval", 5f,
                "Host'un playback durumunu ne sıklıkla yayınlayacağı (saniye).");

            MaxDesyncToleranceSeconds = Config.Bind(
                "Sync", "MaxDesyncTolerance", 1.5f,
                "Bu kadar saniyeden fazla desync olursa pozisyon düzeltilir.");

            ForceResyncKey = Config.Bind(
                "Controls", "ForceResyncKey", KeyCode.F8,
                "Manuel resync tuşu.");

            ShowSyncUI = Config.Bind(
                "UI", "ShowSyncUI", true,
                "Ekranın köşesinde sync durumunu gösteren UI.");

            DebugLogging = Config.Bind(
                "Debug", "DebugLogging", false,
                "Detaylı debug logları.");

            // ── Harmony Patch ──
            _harmony = new Harmony(PluginInfo.PLUGIN_GUID);
            _harmony.PatchAll();

            // Manager'ı hemen oluştur ve sahne yüklenmelerinde garanti altına al
            EnsureManagerExists();
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) => EnsureManagerExists();

            Logger.LogInfo($"[RadioSync] {PluginInfo.PLUGIN_NAME} v{PluginInfo.PLUGIN_VERSION} yüklendi!");
        }

        private static void EnsureManagerExists()
        {
            if (RadioSyncManager.Instance == null)
            {
                var go = new GameObject("TLDRadioSync_Manager");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<RadioSyncManager>();
                Logger?.LogInfo("[RadioSync] Manager oluşturuldu!");
            }
        }

        private void OnDestroy()
        {
            _harmony?.UnpatchSelf();
        }
    }

    // ========================================================================
    // Oyun Referansları - Reflection ile gerçek oyun objelerine erişim
    // ========================================================================
    internal static class GameRefs
    {
        // ── Cache ──
        private static UnityEngine.Object _mainscriptInstance;
        private static UnityEngine.Object _syncScriptInstance;
        private static Type   _mainscriptType;
        private static Type   _syncScriptType;
        private static Type   _custommusicType;
        private static Type   _radioscriptType;
        private static Type   _networkingScriptType;
        private static Type   _hoodType;

        private static Type   _radioCHType;

        // ── Reflection fields/methods cache ──
        private static FieldInfo  _mainSingletonField;
        private static FieldInfo  _mainCustomRadioField;
        private static FieldInfo  _mainClosestRadioField;
        private static FieldInfo  _mainRadioChsAMField;
        private static FieldInfo  _chCurrentClipField;
        private static FieldInfo  _chCTimeField;
        private static FieldInfo  _chStartTimeField;
        private static FieldInfo  _chCMaxTimeField;
        private static FieldInfo  _cmsPathsField;
        private static FieldInfo  _cmsCurrentSongField;
        private static FieldInfo  _cmsNotYetPlayedField;
        private static MethodInfo _cmsLoadOneSongMethod;
        private static MethodInfo _cmsLoadRandomSongMethod;
        private static MethodInfo _cmsSupportedFileMethod;
        private static FieldInfo  _radioSSField; // AudioSource SS (station sound)
        private static FieldInfo  _radioSCField; // AudioSource SC (channel)
        private static FieldInfo  _radioSC2Field;
        private static FieldInfo  _radioONField;
        private static MethodInfo _syncIsHostMethod;
        private static MethodInfo _syncIsConnectedMethod;
        private static FieldInfo  _netSingletonField;
        private static FieldInfo  _netHoodField;
        private static FieldInfo  _hoodIsHostField;
        private static FieldInfo  _hoodIsConnectedField;
        private static FieldInfo  _hoodLobbyIdField;

        public static bool IsInitialized { get; private set; }

        /// <summary>
        /// Oyun objelerini bul ve cache'le. Her frame çağrılmaz,
        /// sadece bir kere veya referans kaybolduğunda çağrılır.
        /// </summary>
        public static bool TryInitialize()
        {
            if (IsInitialized) return true;

            try
            {
                var asm = Assembly.GetAssembly(typeof(UnityEngine.MonoBehaviour));

                // Assembly-CSharp'tan type'ları bul
                var gameAsm = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");

                if (gameAsm == null)
                {
                    RadioSyncPlugin.Logger.LogWarning("[RadioSync] Assembly-CSharp bulunamadı!");
                    return false;
                }

                _mainscriptType       = gameAsm.GetType("mainscript");
                _syncScriptType       = gameAsm.GetType("syncScript");
                _custommusicType      = gameAsm.GetType("custommusicscript");
                _radioscriptType      = gameAsm.GetType("radioscript");
                _radioCHType          = gameAsm.GetType("mainscript+radioCH");
                _networkingScriptType = gameAsm.GetType("GeneszSteamP2PBase.networkingScript");
                _hoodType             = gameAsm.GetType("GeneszSteamP2PBase.SteamP2PNetworkingUnderTheHoodScript");

                if (_mainscriptType == null || _syncScriptType == null ||
                    _custommusicType == null || _radioscriptType == null)
                {
                    RadioSyncPlugin.Logger.LogWarning(
                        "[RadioSync] Oyun type'ları bulunamadı! " +
                        $"main={_mainscriptType != null}, sync={_syncScriptType != null}, " +
                        $"music={_custommusicType != null}, radio={_radioscriptType != null}");
                    return false;
                }

                // ── mainscript field'ları ──
                _mainSingletonField    = _mainscriptType.GetField("s",
                    BindingFlags.Public | BindingFlags.Static);
                _mainCustomRadioField  = _mainscriptType.GetField("customRadio",
                    BindingFlags.Public | BindingFlags.Instance);
                _mainClosestRadioField = _mainscriptType.GetField("closestRadioToPlayer",
                    BindingFlags.Public | BindingFlags.Instance);
                _mainRadioChsAMField   = _mainscriptType.GetField("radioChsAM",
                    BindingFlags.Public | BindingFlags.Instance);

                // ── mainscript+radioCH field'ları ──
                if (_radioCHType != null)
                {
                    _chCurrentClipField = _radioCHType.GetField("currentClip",
                        BindingFlags.Public | BindingFlags.Instance);
                    _chCTimeField       = _radioCHType.GetField("cTime",
                        BindingFlags.Public | BindingFlags.Instance);
                    _chStartTimeField   = _radioCHType.GetField("startTime",
                        BindingFlags.Public | BindingFlags.Instance);
                    _chCMaxTimeField    = _radioCHType.GetField("cMaxTime",
                        BindingFlags.Public | BindingFlags.Instance);
                }

                // ── custommusicscript field/method'ları ──
                _cmsPathsField          = _custommusicType.GetField("paths",
                    BindingFlags.Public | BindingFlags.Instance);
                _cmsCurrentSongField    = _custommusicType.GetField("currentSong",
                    BindingFlags.Public | BindingFlags.Instance);
                _cmsNotYetPlayedField   = _custommusicType.GetField("notYetPlayed",
                    BindingFlags.Public | BindingFlags.Instance);
                _cmsLoadOneSongMethod   = _custommusicType.GetMethod("LoadOneSong",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _cmsLoadRandomSongMethod = _custommusicType.GetMethod("LoadRandomSong",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _cmsSupportedFileMethod = _custommusicType.GetMethod("SupportedFile",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                // ── radioscript field'ları ──
                _radioSSField  = _radioscriptType.GetField("SS",
                    BindingFlags.Public | BindingFlags.Instance);
                _radioSCField  = _radioscriptType.GetField("SC",
                    BindingFlags.Public | BindingFlags.Instance);
                _radioSC2Field = _radioscriptType.GetField("SC2",
                    BindingFlags.Public | BindingFlags.Instance);
                _radioONField  = _radioscriptType.GetField("ON",
                    BindingFlags.Public | BindingFlags.Instance);

                // ── syncScript ve P2P hood method/field'ları (Public/NonPublic + Instance/Static) ──
                const BindingFlags anyFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                _syncIsHostMethod      = _syncScriptType.GetMethod("IsHost", anyFlags);
                _syncIsConnectedMethod = _syncScriptType.GetMethod("IsConnected", anyFlags);

                if (_networkingScriptType != null && _hoodType != null)
                {
                    _netSingletonField    = _networkingScriptType.GetField("s", anyFlags);
                    _netHoodField         = _networkingScriptType.GetField("hood", anyFlags);
                    _hoodIsHostField      = _hoodType.GetField("isHost", anyFlags);
                    _hoodIsConnectedField = _hoodType.GetField("isConnected", anyFlags);
                    _hoodLobbyIdField     = _hoodType.GetField("ConnectedLobbyID", anyFlags);
                }

                IsInitialized = true;
                RadioSyncPlugin.Logger.LogInfo("[RadioSync] Oyun referansları başarıyla yüklendi!");
                return true;
            }
            catch (Exception ex)
            {
                RadioSyncPlugin.Logger.LogError($"[RadioSync] Initialize hatası: {ex.Message}");
                return false;
            }
        }

        /// <summary>Runtime singleton instance'ları bul</summary>
        public static bool FindInstances()
        {
            if (!IsInitialized) return false;

            if (_mainscriptInstance == null)
                _mainscriptInstance = UnityEngine.Object.FindObjectOfType(_mainscriptType);

            if (_syncScriptInstance == null)
                _syncScriptInstance = UnityEngine.Object.FindObjectOfType(_syncScriptType);

            return _mainscriptInstance != null && _syncScriptInstance != null;
        }

        // ── Public Accessors ──

        public static object GetHood()
        {
            if (_netSingletonField == null || _netHoodField == null) return null;
            var net = _netSingletonField.GetValue(null);
            if (net == null) return null;
            return _netHoodField.GetValue(net);
        }

        public static CSteamID GetConnectedLobbyID()
        {
            try
            {
                var hood = GetHood();
                if (hood != null && _hoodLobbyIdField != null)
                    return (CSteamID)_hoodLobbyIdField.GetValue(hood);
            }
            catch { }
            return CSteamID.Nil;
        }

        public static bool IsHost()
        {
            var hood = GetHood();
            if (hood != null && _hoodIsHostField != null)
                return (bool)_hoodIsHostField.GetValue(hood);

            if (_syncIsHostMethod != null)
            {
                object target = _syncIsHostMethod.IsStatic ? null : (object)_syncScriptInstance;
                if (_syncIsHostMethod.IsStatic || target != null)
                    return (bool)_syncIsHostMethod.Invoke(target, null);
            }
            return false;
        }

        public static bool IsConnected()
        {
            var hood = GetHood();
            if (hood != null && _hoodIsConnectedField != null)
                return (bool)_hoodIsConnectedField.GetValue(hood);

            if (_syncIsConnectedMethod != null)
            {
                object target = _syncIsConnectedMethod.IsStatic ? null : (object)_syncScriptInstance;
                if (_syncIsConnectedMethod.IsStatic || target != null)
                    return (bool)_syncIsConnectedMethod.Invoke(target, null);
            }
            return false;
        }

        public static object GetSyncScript() => _syncScriptInstance;
        public static Type   GetSyncScriptType() => _syncScriptType;

        public static object GetCustomMusicScript()
        {
            if (_mainscriptInstance == null || _mainCustomRadioField == null) return null;
            return _mainCustomRadioField.GetValue(_mainscriptInstance);
        }

        public static object GetClosestRadio()
        {
            if (_mainscriptInstance == null || _mainClosestRadioField == null) return null;
            return _mainClosestRadioField.GetValue(_mainscriptInstance);
        }

        public static List<string> GetCustomMusicPaths(object cms)
        {
            if (cms == null || _cmsPathsField == null) return null;
            return _cmsPathsField.GetValue(cms) as List<string>;
        }

        public static int GetCurrentSongIndex(object cms)
        {
            if (cms == null || _cmsCurrentSongField == null) return -1;
            return (int)_cmsCurrentSongField.GetValue(cms);
        }

        public static void SetCurrentSongIndex(object cms, int index)
        {
            if (cms == null || _cmsCurrentSongField == null) return;
            _cmsCurrentSongField.SetValue(cms, index);
        }

        public static Coroutine LoadOneSong(object cms, string path)
        {
            if (cms == null || _cmsLoadOneSongMethod == null) return null;
            var mb = cms as MonoBehaviour;
            if (mb == null) return null;
            var enumerator = _cmsLoadOneSongMethod.Invoke(cms, new object[] { path }) as IEnumerator;
            if (enumerator != null)
                return mb.StartCoroutine(enumerator);
            return null;
        }

        public static AudioSource GetRadioAudioSource(object radio)
        {
            if (radio == null || _radioSSField == null) return null;
            return _radioSSField.GetValue(radio) as AudioSource;
        }

        public static AudioSource GetRadioChannelSource(object radio)
        {
            if (radio == null || _radioSCField == null) return null;
            return _radioSCField.GetValue(radio) as AudioSource;
        }

        public static object GetCustomRadioChannel()
        {
            if (_mainscriptInstance == null || _mainRadioChsAMField == null) return null;
            var list = _mainRadioChsAMField.GetValue(_mainscriptInstance) as System.Collections.IList;
            if (list == null || list.Count <= 2) return null;
            return list[2]; // Custom Radio = radioChsAM[2]
        }

        public static AudioClip GetCustomChannelClip()
        {
            var ch = GetCustomRadioChannel();
            if (ch == null || _chCurrentClipField == null) return null;
            return _chCurrentClipField.GetValue(ch) as AudioClip;
        }

        public static float GetCustomChannelTime()
        {
            var ch = GetCustomRadioChannel();
            if (ch == null || _chCTimeField == null) return 0f;
            return (float)_chCTimeField.GetValue(ch);
        }

        public static void SetCustomChannelTime(float time)
        {
            var ch = GetCustomRadioChannel();
            if (ch == null) return;
            _chCTimeField?.SetValue(ch, time);
            _chStartTimeField?.SetValue(ch, Time.time - time);
        }

        public static AudioSource GetRadioChannelSource2(object radio)
        {
            if (radio == null || _radioSC2Field == null) return null;
            return _radioSC2Field.GetValue(radio) as AudioSource;
        }

        public static bool IsRadioOn(object radio)
        {
            if (radio == null || _radioONField == null) return false;
            return (bool)_radioONField.GetValue(radio);
        }
    }

    // ========================================================================
    // Ana Sync Manager - MonoBehaviour
    // ========================================================================
    public class RadioSyncManager : MonoBehaviour
    {
        public static RadioSyncManager Instance { get; private set; }

        // ── Durum ──
        private float  _syncTimer       = 0f;
        private float  _initTimer       = 0f;
        private bool   _initialized     = false;
        private string _lastSentSong    = "";
        private float  _lastSentTime    = 0f;
        private int    _lastSentIndex   = -1;
        private bool   _lastSentPlaying = false;

        // UI
        private float  _uiMessageTimer  = 0f;
        private string _uiMessage       = "";
        private string _currentStatus   = "Başlatılıyor...";

        // Sync alımı
        private bool  _pendingSync     = false;
        private string _pendingSongName = "";
        private float  _pendingTime     = 0f;
        private bool   _pendingPlaying  = false;

        // Custom radio klasörü
        private static string CustomRadioFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                         "TheLongDrive", "CustomRadio");

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private void Update()
        {
            // ── Başlatma ──
            if (!_initialized)
            {
                _initTimer += Time.deltaTime;
                if (_initTimer >= 3f) // İlk 3 saniye bekle, oyun yüklensin
                {
                    _initTimer = 0f;
                    if (GameRefs.TryInitialize() && GameRefs.FindInstances())
                    {
                        _initialized = true;
                        _currentStatus = "Hazır";
                        RadioSyncPlugin.Logger.LogInfo("[RadioSync] Manager başlatıldı!");
                    }
                }
                return;
            }

            // Instance'ları güncelle (sahne değişebilir)
            GameRefs.FindInstances();

            if (!GameRefs.IsConnected())
            {
                _currentStatus = "Bağlı değil";
                return;
            }

            // ── Host: Periyodik sync yayını ──
            if (GameRefs.IsHost())
            {
                _currentStatus = "Host (DJ)";
                _syncTimer += Time.deltaTime;

                if (_syncTimer >= RadioSyncPlugin.SyncIntervalSeconds.Value)
                {
                    _syncTimer = 0f;
                    SendCustomRadioSync();
                }
            }
            else
            {
                _currentStatus = "Client";

                // Pending sync varsa uygula
                if (_pendingSync)
                {
                    _pendingSync = false;
                    ApplyReceivedSync();
                }
            }

            // ── Force resync tuşu ──
            if (Input.GetKeyDown(RadioSyncPlugin.ForceResyncKey.Value))
            {
                if (GameRefs.IsHost())
                {
                    SendCustomRadioSync();
                    ShowUIMessage("Sync gönderildi!");
                }
                else
                {
                    ShowUIMessage("Resync bekleniyor...");
                    // Client, host'a özel mesaj gönderemez (mevcut oyun protokolünde yok)
                    // Ama bir sonraki periyodik sync'te düzelir
                }
            }

            // UI timer
            if (_uiMessageTimer > 0f)
                _uiMessageTimer -= Time.deltaTime;
        }

        // ====================================================================
        // HOST: Custom radio durumunu yayınla
        // ====================================================================
        private void SendCustomRadioSync()
        {
            var cms = GameRefs.GetCustomMusicScript();
            if (cms == null) return;

            var paths = GameRefs.GetCustomMusicPaths(cms);
            int currentSong = GameRefs.GetCurrentSongIndex(cms);

            if (paths == null || currentSong < 0 || currentSong >= paths.Count)
                return;

            string songFileName = Path.GetFileName(paths[currentSong]);
            float  playbackTime = GameRefs.GetCustomChannelTime();

            var radio = GameRefs.GetClosestRadio();
            bool isPlaying = radio == null || GameRefs.IsRadioOn(radio);

            // Eğer radyonun SC AudioSource'u şu an bu klibi çalıyorsa daha güncel süreyi al
            if (radio != null)
            {
                var sc = GameRefs.GetRadioChannelSource(radio);
                var chClip = GameRefs.GetCustomChannelClip();
                if (sc != null && chClip != null && sc.clip == chClip && sc.isPlaying)
                {
                    playbackTime = sc.time;
                }
            }

            _lastSentSong    = songFileName;
            _lastSentTime    = playbackTime;
            _lastSentIndex   = currentSong;
            _lastSentPlaying = isPlaying;

            // ── Byte paketi oluştur ──
            // Format: [MsgType:1][SongNameLen:2][SongName:N][PlaybackTime:4][IsPlaying:1]
            byte[] songBytes  = Encoding.UTF8.GetBytes(songFileName);
            int    packetSize = 1 + 2 + songBytes.Length + 4 + 1;
            byte[] packet     = new byte[packetSize];

            int offset = 0;
            packet[offset++] = 254;
            packet[offset++] = (byte)(songBytes.Length & 0xFF);
            packet[offset++] = (byte)((songBytes.Length >> 8) & 0xFF);
            Buffer.BlockCopy(songBytes, 0, packet, offset, songBytes.Length);
            offset += songBytes.Length;

            byte[] timeBytes = BitConverter.GetBytes(playbackTime);
            Buffer.BlockCopy(timeBytes, 0, packet, offset, 4);
            offset += 4;

            packet[offset++] = isPlaying ? (byte)1 : (byte)0;

            BroadcastPacket(packet);

            if (RadioSyncPlugin.DebugLogging.Value)
            {
                RadioSyncPlugin.Logger.LogInfo(
                    $"[RadioSync] SENT: {songFileName} @ {playbackTime:F1}s, playing={isPlaying}");
            }
        }

        // ====================================================================
        // Steam P2P Packet Gönderimi (Broadcast)
        // ====================================================================
        private void BroadcastPacket(byte[] data)
        {
            try
            {
                // Lobideki tüm oyunculara gönder
                int memberCount = SteamMatchmaking.GetNumLobbyMembers(GetCurrentLobbyID());

                for (int i = 0; i < memberCount; i++)
                {
                    CSteamID member = SteamMatchmaking.GetLobbyMemberByIndex(
                        GetCurrentLobbyID(), i);

                    // Kendimize gönderme
                    if (member == SteamUser.GetSteamID()) continue;

                    SteamNetworking.SendP2PPacket(
                        member, data, (uint)data.Length,
                        EP2PSend.k_EP2PSendReliable,
                        1  // Channel 1 (oyun channel 0 kullanır, biz 1 kullanalım)
                    );
                }
            }
            catch (Exception ex)
            {
                RadioSyncPlugin.Logger.LogError(
                    $"[RadioSync] Paket gönderilemedi: {ex.Message}");
            }
        }

        // ====================================================================
        // Lobby ID'yi al (oyunun mevcut lobby'si)
        // ====================================================================
        private CSteamID GetCurrentLobbyID()
        {
            return GameRefs.GetConnectedLobbyID();
        }

        // ====================================================================
        // CLIENT: Alınan sync'i işle
        // ====================================================================
        public void OnReceiveCustomRadioSync(byte[] packet)
        {
            try
            {
                int offset = 1; // İlk byte message type, zaten kontrol edildi

                // Song name length
                int nameLen = packet[offset] | (packet[offset + 1] << 8);
                offset += 2;

                // Song name
                string songName = Encoding.UTF8.GetString(packet, offset, nameLen);
                offset += nameLen;

                // Playback time
                float playbackTime = BitConverter.ToSingle(packet, offset);
                offset += 4;

                // Is playing
                bool isPlaying = packet[offset] == 1;

                if (RadioSyncPlugin.DebugLogging.Value)
                {
                    RadioSyncPlugin.Logger.LogInfo(
                        $"[RadioSync] RECV: {songName} @ {playbackTime:F1}s, " +
                        $"playing={isPlaying}");
                }

                // Sync verisini kaydet, Update'te uygulanacak (thread safety)
                _pendingSync     = true;
                _pendingSongName = songName;
                _pendingTime     = playbackTime;
                _pendingPlaying  = isPlaying;
            }
            catch (Exception ex)
            {
                RadioSyncPlugin.Logger.LogError(
                    $"[RadioSync] Paket parse hatası: {ex.Message}");
            }
        }

        // ====================================================================
        // CLIENT: Sync'i uygula
        // ====================================================================
        private void ApplyReceivedSync()
        {
            if (GameRefs.IsHost()) return; // Host kendi durumunu uygulamaz

            var cms = GameRefs.GetCustomMusicScript();
            if (cms == null) return;

            var paths = GameRefs.GetCustomMusicPaths(cms);
            if (paths == null || paths.Count == 0)
            {
                // Client hiç radyoyu açmadıysa paths boş olabilir, klasörü tara
                if (Directory.Exists(CustomRadioFolder) && paths != null)
                {
                    var exts = new[] { ".mp3", ".ogg", ".wav" };
                    foreach (var f in Directory.GetFiles(CustomRadioFolder))
                    {
                        if (exts.Contains(Path.GetExtension(f).ToLowerInvariant()))
                            paths.Add(f);
                    }
                }
            }

            if (paths == null || paths.Count == 0) return;

            // ── Doğru şarkıyı bul ──
            string matchedPath = FindMatchingTrack(paths, _pendingSongName);

            if (matchedPath != null)
            {
                int matchedIndex = paths.IndexOf(matchedPath);
                int currentIndex = GameRefs.GetCurrentSongIndex(cms);
                var currentClip  = GameRefs.GetCustomChannelClip();

                // Şarkı değiştiyse veya henüz klip yüklenmediyse yükle
                if (currentIndex != matchedIndex || currentClip == null)
                {
                    GameRefs.SetCurrentSongIndex(cms, matchedIndex);
                    GameRefs.LoadOneSong(cms, matchedPath);

                    StartCoroutine(SetPlaybackPositionAfterLoad(_pendingTime));
                    ShowUIMessage($"♫ {Path.GetFileNameWithoutExtension(_pendingSongName)}");
                }
                else
                {
                    // Aynı şarkı - sadece pozisyon düzelt
                    float currentTime = GameRefs.GetCustomChannelTime();
                    var radio = GameRefs.GetClosestRadio();
                    var sc = radio != null ? GameRefs.GetRadioChannelSource(radio) : null;
                    if (sc != null && sc.clip == currentClip && sc.isPlaying)
                        currentTime = sc.time;

                    float diff = Mathf.Abs(currentTime - _pendingTime);
                    if (diff > RadioSyncPlugin.MaxDesyncToleranceSeconds.Value)
                    {
                        ApplyChannelTime(_pendingTime);
                        ShowUIMessage($"🔄 Pozisyon düzeltildi ({diff:F1}s)");
                    }
                }
            }
            else
            {
                ShowUIMessage($"⚠ Şarkı bulunamadı: {_pendingSongName}");
                RadioSyncPlugin.Logger.LogWarning(
                    $"[RadioSync] Şarkı yerel klasörde yok: {_pendingSongName}");
            }
        }

        private void ApplyChannelTime(float targetTime)
        {
            var clip = GameRefs.GetCustomChannelClip();
            if (clip == null) return;

            float clamped = Mathf.Clamp(targetTime, 0f, Mathf.Max(0.1f, clip.length - 0.1f));
            GameRefs.SetCustomChannelTime(clamped);

            var radio = GameRefs.GetClosestRadio();
            if (radio != null)
            {
                var sc = GameRefs.GetRadioChannelSource(radio);
                if (sc != null && sc.clip == clip)
                    sc.time = clamped;

                var sc2 = GameRefs.GetRadioChannelSource2(radio);
                if (sc2 != null && sc2.clip == clip)
                    sc2.time = clamped;
            }
        }

        // ====================================================================
        // Yükleme sonrası pozisyon ayarla
        // ====================================================================
        private IEnumerator SetPlaybackPositionAfterLoad(float targetTime)
        {
            AudioClip prevClip = GameRefs.GetCustomChannelClip();
            float waited = 0f;

            // LoadOneSong yeni klibi radioChsAM[2].currentClip'e atayana kadar bekle
            while (waited < 6f)
            {
                var cur = GameRefs.GetCustomChannelClip();
                if (cur != null && cur != prevClip && cur.loadState == AudioDataLoadState.Loaded)
                    break;

                yield return new WaitForSeconds(0.15f);
                waited += 0.15f;
            }

            if (GameRefs.GetCustomChannelClip() != null)
            {
                ApplyChannelTime(targetTime + waited);
            }
        }

        // ====================================================================
        // Yerel klasörde eşleşen şarkıyı bul
        // ====================================================================
        private string FindMatchingTrack(List<string> localPaths, string remoteName)
        {
            // Öncelik 1: Tam dosya adı eşleşmesi
            foreach (var path in localPaths)
            {
                if (Path.GetFileName(path).Equals(remoteName, StringComparison.OrdinalIgnoreCase))
                    return path;
            }

            // Öncelik 2: Uzantısız isim eşleşmesi (farklı format olabilir)
            string remoteNoExt = Path.GetFileNameWithoutExtension(remoteName);
            foreach (var path in localPaths)
            {
                if (Path.GetFileNameWithoutExtension(path)
                    .Equals(remoteNoExt, StringComparison.OrdinalIgnoreCase))
                    return path;
            }

            return null;
        }

        // ====================================================================
        // UI
        // ====================================================================
        private void ShowUIMessage(string msg)
        {
            _uiMessage = msg;
            _uiMessageTimer = 4f;
        }

        private void OnGUI()
        {
            if (!RadioSyncPlugin.ShowSyncUI.Value) return;
            if (!_initialized) return;

            GUIStyle boxStyle = new GUIStyle(GUI.skin.box);
            boxStyle.fontSize = 13;
            boxStyle.alignment = TextAnchor.MiddleLeft;
            boxStyle.padding = new RectOffset(8, 8, 4, 4);
            boxStyle.normal.textColor = Color.white;

            float w = 300f;
            float h = 28f;
            float x = Screen.width - w - 10f;
            float y = 10f;

            // Ana durum
            string songInfo = "";
            var cms = GameRefs.GetCustomMusicScript();
            if (cms != null)
            {
                var paths = GameRefs.GetCustomMusicPaths(cms);
                int idx = GameRefs.GetCurrentSongIndex(cms);
                if (paths != null && idx >= 0 && idx < paths.Count)
                    songInfo = " | " + Path.GetFileNameWithoutExtension(paths[idx]);
            }

            string statusText = $"🎵 Radio Sync [{_currentStatus}]{songInfo}";
            GUI.Box(new Rect(x, y, w, h), statusText, boxStyle);

            // Geçici mesaj
            if (_uiMessageTimer > 0f && !string.IsNullOrEmpty(_uiMessage))
            {
                GUI.Box(new Rect(x, y + h + 4f, w, h), _uiMessage, boxStyle);
            }
        }
    }

    // ========================================================================
    // Harmony Patch #1: P2P Packet Dinleyici
    // ========================================================================
    // Oyun P2P paketleri ReadP2PPacket ile okur.
    // Biz, oyunun packet okuma loop'una girip kendi message type'ımızı
    // (254) kontrol ediyoruz.
    // ========================================================================
    [HarmonyPatch]
    public static class P2PPacketListenerPatch
    {
        /// <summary>
        /// Steam P2P paketlerini dinle. Oyun her frame ReadP2PPacket
        /// çağırır, biz Update sonrasında kendi channel'ımızı kontrol ederiz.
        /// </summary>
        static MethodBase TargetMethod()
        {
            // syncScript.Update'i yamalıyoruz
            var gameAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");

            var syncType = gameAsm?.GetType("syncScript");
            if (syncType == null) return null;

            return AccessTools.Method(syncType, "Update");
        }

        static bool Prepare()
        {
            return TargetMethod() != null;
        }

        /// <summary>
        /// syncScript.Update'ten SONRA çalışır.
        /// Kendi P2P channel'ımızdaki (channel 1) paketleri okur.
        /// </summary>
        static void Postfix()
        {
            if (RadioSyncManager.Instance == null) return;

            try
            {
                // Channel 1'deki paketleri oku (oyun channel 0 kullanır)
                uint msgSize;
                while (SteamNetworking.IsP2PPacketAvailable(out msgSize, 1))
                {
                    byte[] data = new byte[msgSize];
                    uint bytesRead;
                    CSteamID sender;

                    if (SteamNetworking.ReadP2PPacket(
                        data, msgSize, out bytesRead, out sender, 1))
                    {
                        if (bytesRead > 0 && data[0] == 254) // Bizim message type
                        {
                            RadioSyncManager.Instance.OnReceiveCustomRadioSync(data);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (RadioSyncPlugin.DebugLogging.Value)
                {
                    RadioSyncPlugin.Logger.LogError(
                        $"[RadioSync] P2P read hatası: {ex.Message}");
                }
            }
        }
    }

    // ========================================================================
    // Harmony Patch #2: Custom Radio Şarkı Değiştirme
    // ========================================================================
    // Host şarkı değiştirdiğinde anında sync gönder (periyodik sync'i bekleme)
    // ========================================================================
    [HarmonyPatch]
    public static class CustomMusicLoadPatch
    {
        static MethodBase TargetMethod()
        {
            var gameAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");

            var cmsType = gameAsm?.GetType("custommusicscript");
            if (cmsType == null) return null;

            // LoadRandomSong çağrıldığında = yeni şarkı
            return AccessTools.Method(cmsType, "LoadRandomSong");
        }

        static bool Prepare()
        {
            return TargetMethod() != null;
        }

        /// <summary>
        /// Client'ta oyunun kendi kendine rastgele başka şarkı yüklemesini engelle.
        /// </summary>
        static bool Prefix()
        {
            if (GameRefs.IsInitialized && GameRefs.IsConnected() && !GameRefs.IsHost())
            {
                return false; // Client rastgele şarkı açamaz, host'u bekler
            }
            return true;
        }

        /// <summary>
        /// custommusicscript.LoadRandomSong() çağrıldıktan SONRA,
        /// host ise hemen sync gönder.
        /// </summary>
        static void Postfix(object __instance)
        {
            if (!GameRefs.IsInitialized) return;
            if (!GameRefs.IsConnected() || !GameRefs.IsHost()) return;

            // Kısa gecikmeyle gönder (AudioSource'un güncellenmesini bekle)
            if (RadioSyncManager.Instance != null)
            {
                RadioSyncManager.Instance.StartCoroutine(
                    DelayedSync());
            }
        }

        private static IEnumerator DelayedSync()
        {
            yield return new WaitForSeconds(1f); // Şarkı yüklenene kadar bekle
            // SendCustomRadioSync'i tetikle (reflection ile private method)
            var sendMethod = typeof(RadioSyncManager).GetMethod("SendCustomRadioSync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            sendMethod?.Invoke(RadioSyncManager.Instance, null);
        }
    }

    // ========================================================================
    // Harmony Patch #3: Radio Açma/Kapama Sync
    // ========================================================================
    [HarmonyPatch]
    public static class RadioTogglePatch
    {
        static MethodBase TargetMethod()
        {
            var gameAsm = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");

            var radioType = gameAsm?.GetType("radioscript");
            if (radioType == null) return null;

            return AccessTools.Method(radioType, "TurnRadio");
        }

        static bool Prepare()
        {
            return TargetMethod() != null;
        }

        /// <summary>
        /// Radyo açılıp kapatıldığında host ise sync gönder.
        /// TurnRadio(bool a) — a = açık/kapalı
        /// </summary>
        static void Postfix(bool a)
        {
            if (!GameRefs.IsInitialized) return;
            if (!GameRefs.IsConnected() || !GameRefs.IsHost()) return;

            if (RadioSyncManager.Instance != null)
            {
                RadioSyncManager.Instance.StartCoroutine(
                    DelayedToggleSync());
            }
        }

        private static IEnumerator DelayedToggleSync()
        {
            yield return new WaitForSeconds(0.3f);
            var sendMethod = typeof(RadioSyncManager).GetMethod("SendCustomRadioSync",
                BindingFlags.NonPublic | BindingFlags.Instance);
            sendMethod?.Invoke(RadioSyncManager.Instance, null);
        }
    }
}
