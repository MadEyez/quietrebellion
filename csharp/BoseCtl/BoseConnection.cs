/*
 * BoseConnection.cs – High-level BMAP operations for QC Ultra (wolverine).
 *
 * Port of bosectl/python/pybmap/connection.py (read + write paths).
 *
 * Each method maps directly to one or two BMAP round-trips. Addresses and
 * parsers are imported from QcUltra2 so this class stays protocol-agnostic.
 * Adding a new device requires only a new feature-map class and changing
 * the static factory to select the right one.
 */

namespace BoseCtl;

public sealed class BoseConnection : IAsyncDisposable
{
    private readonly IAsyncDisposable _transport;
    private readonly WinsockRfcommTransport _t;
    private readonly bool            _debug;

    public BoseConnection(WinsockRfcommTransport transport, bool debug = false)
    {
        _t         = transport;
        _transport = transport;
        _debug     = debug;
    }

    // ── Factories ─────────────────────────────────────────────────────────────

    public static async Task<BoseConnection> ConnectAsync(
        DiscoveredDevice device, bool debug = false)
    {
        // Use raw Winsock AF_BTH to connect directly to RFCOMM channel 2,
        // bypassing SDP. Pass BluetoothAddress (ulong) directly to avoid
        // any MAC string parsing.
        var transport = await WinsockRfcommTransport.ConnectAsync(
            device.BluetoothAddress, QcUltra2.RfcommChannel, debug);
        return new BoseConnection(transport, debug);
    }

    // ── Write Operations ──────────────────────────────────────────────────────

    // ...existing SetModeAsync, SetCncLevelAsync, SetAncAsync, SetSpatialAsync...

    /// <summary>
    /// Set wind-block on/off.
    /// bmap: GET [31.10] then SETGET [31.10].
    /// </summary>
    public async Task SetWindBlockAsync(bool enabled)
    {
        var s = await AudioSettingsAsync();
        await WriteAudioSettingsAsync(s with { WindBlock = enabled });
    }

    /// <summary>
    /// Set sidetone level (0=off, 1=high, 2=medium, 3=low).
    /// bmap: SETGET [1.11] payload=[1, level]
    /// </summary>
    public async Task SetSidetoneAsync(int level)
    {
        var (fb, fn) = QcUltra2.Sidetone;
        var pkt = BmapProtocol.Build(fb, fn, Op.SetGet, QcUltra2.BuildSidetone(level));
        var raw = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
    }

    /// <summary>
    /// Toggle multipoint on/off.
    /// bmap: SETGET [1.10] payload=[1] on / [0] off
    /// </summary>
    public async Task SetMultipointAsync(bool enabled)
    {
        var (fb, fn) = QcUltra2.Multipoint;
        var pkt = BmapProtocol.Build(fb, fn, Op.SetGet, QcUltra2.BuildToggle(enabled));
        var raw = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
    }

    /// <summary>
    /// Set one EQ band.
    /// bmap: SETGET [1.7] payload=[value_signed_byte, band_id]
    /// band_id: 0=Bass, 1=Mid, 2=Treble   value: -10..+10
    /// </summary>
    public async Task SetEqBandAsync(int bandId, int value)
    {
        if (value < -10 || value > 10)
            throw new ArgumentOutOfRangeException(nameof(value), "EQ value must be -10..+10");
        var (fb, fn) = QcUltra2.Eq;
        var pkt = BmapProtocol.Build(fb, fn, Op.SetGet, QcUltra2.BuildEqBand(value, bandId));
        var raw = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
    }

    /// <summary>
    /// Change device Bluetooth display name.
    /// bmap: SETGET [1.2] payload=UTF-8 name bytes
    /// </summary>
    public async Task SetDeviceNameAsync(string name)
    {
        var (fb, fn) = QcUltra2.ProductName;
        var pkt = BmapProtocol.Build(fb, fn, Op.SetGet, QcUltra2.BuildDeviceName(name));
        var raw = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
    }

    // ── Additional Read Operations ────────────────────────────────────────────

    /// <summary>
    /// Sidetone level: 0=off, 1=high, 2=medium, 3=low.
    /// bmap: GET [1.11] → [persist, level]
    /// </summary>
    public async Task<int> SidetoneAsync()
    {
        var (fb, fn) = QcUltra2.Sidetone;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseSidetone(resp.Payload);
    }

    /// <summary>
    /// Multipoint connection enabled.
    /// bmap: GET [1.10] → payload[0] bit-1
    /// </summary>
    public async Task<bool> MultipointAsync()
    {
        var (fb, fn) = QcUltra2.Multipoint;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseMultipoint(resp.Payload);
    }

    /// <summary>
    /// Battery level 0–100 %.
    /// bmap: GET [2.2] → payload[0]
    /// </summary>
    public async Task<int> BatteryAsync()
    {
        var (fb, fn) = QcUltra2.Battery;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseBattery(resp.Payload);
    }

    /// <summary>
    /// Firmware version string.
    /// bmap: GET [0.5] → ASCII string
    /// </summary>
    public async Task<string> FirmwareAsync()
    {
        var (fb, fn) = QcUltra2.Firmware;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseFirmware(resp.Payload);
    }

    /// <summary>
    /// Device Bluetooth name.
    /// bmap: GET [1.2] → [flag, ...utf8_name]
    /// </summary>
    public async Task<string> DeviceNameAsync()
    {
        var (fb, fn) = QcUltra2.ProductName;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseProductName(resp.Payload);
    }

    /// <summary>
    /// Current noise-control mode index.
    /// bmap: GET [31.3] → [mode_index]
    /// </summary>
    public async Task<int> ModeIndexAsync()
    {
        var (fb, fn) = QcUltra2.CurrentMode;
        var resp = await GetAsync(fb, fn);
        return resp.Payload.Length > 0 ? resp.Payload[0] : -1;
    }

    /// <summary>
    /// Current mode as a human-readable name ("quiet", "aware", "immersion", "cinema",
    /// or "custom(N)" for user-defined profiles).
    /// </summary>
    public async Task<string> ModeNameAsync()
    {
        int idx = await ModeIndexAsync();
        return QcUltra2.ModeNames.TryGetValue(idx, out var name) ? name : $"custom({idx})";
    }

    /// <summary>
    /// Current audio settings (CNC level, ANC toggle, spatial, wind block).
    /// bmap: GET [31.10] → 5-byte payload
    /// </summary>
    public async Task<AudioSettings> AudioSettingsAsync()
    {
        var (fb, fn) = QcUltra2.AudioSettings;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseAudioSettings(resp.Payload);
    }

    /// <summary>
    /// EQ bands (Bass, Mid, Treble with min/max/current).
    /// bmap: GET [1.7] → 4-byte groups per band
    /// </summary>
    public async Task<List<EqBand>> EqAsync()
    {
        var (fb, fn) = QcUltra2.Eq;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseEq(resp.Payload);
    }

    /// <summary>
    /// All mode configurations. Returns dict of index → display name.
    /// Preset slots 0-3 come from QcUltra2.ModeNames; custom slots (4-10)
    /// are populated by draining STATUS [31.6] packets from GetAllModes START.
    /// bmap: START [31.1] → drain multiple STATUS [31.6] packets
    /// </summary>
    public async Task<Dictionary<int, string>> GetAllModeNamesAsync()
    {
        var (fb, fn) = QcUltra2.GetAllModes;
        var pkt       = BmapProtocol.Build(fb, fn, Op.Start);
        var raw       = await _t.SendRecvAsync(pkt, drain: true);
        var responses = BmapProtocol.ParseAll(raw);

        // Seed with known preset names
        var names = new Dictionary<int, string>(
            QcUltra2.ModeNames.ToDictionary(kv => kv.Key, kv => kv.Value));

        var (cfgFb, cfgFn) = QcUltra2.ModeConfigStatus;
        foreach (var r in responses)
        {
            if (r.FBlock == cfgFb && r.Func == cfgFn && r.Operator == Op.Status)
            {
                var parsed = QcUltra2.ParseModeConfigBasic(r.Payload);
                if (parsed.HasValue)
                    names[parsed.Value.idx] = parsed.Value.name;
            }
        }
        if (_debug)
            Console.WriteLine($"[bose] modes: " +
                string.Join(", ", names.Select(kv => $"{kv.Key}={kv.Value}")));
        return names;
    }

    /// <summary>
    /// Switch to any mode by raw index (preset 0-3 or custom 4-10).
    /// bmap: START [31.3] payload=[mode_index, announce_flag]
    /// </summary>
    public async Task SetModeByIndexAsync(int index, bool announce = false)
    {
        var (fb, fn)  = QcUltra2.CurrentMode;
        byte[] payload = new byte[] { (byte)index, (byte)(announce ? 1 : 0) };
        var pkt  = BmapProtocol.Build(fb, fn, Op.Start, payload);
        var raw  = await _t.SendRecvAsync(pkt);
        var resp = BmapProtocol.Parse(raw);
        ThrowIfError(resp);
        if (_debug && resp is not null)
            Console.WriteLine($"[bose] set_mode_by_index({index}): {resp.Format()}");
    }

    /// <summary>
    /// Active audio source (type + Bluetooth MAC of sending device).
    /// bmap: GET [5.1] → [supported_hi, supported_lo, type, ...mac]
    /// </summary>
    public async Task<(string type, string? mac)> GetSourceAsync()
    {
        var (fb, fn) = QcUltra2.Source;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParseSource(resp.Payload);
    }

    /// <summary>
    /// Bluetooth devices currently paired with the headphone.
    /// bmap: GET [4.4] → [flags, mac1(6), mac2(6), ...]
    /// </summary>
    public async Task<List<string>> GetPairedDeviceMacsAsync()
    {
        var (fb, fn) = QcUltra2.PairedDevices;
        var resp = await GetAsync(fb, fn);
        return QcUltra2.ParsePairedDevices(resp.Payload);
    }

    /// <summary>
    /// Route audio to a different paired Bluetooth device.
    /// bmap: START [4.12] payload=[0x82, mac0…mac5]
    /// The target MAC is the BT address of the device to receive audio
    /// (e.g. your phone's MAC when you want to switch from PC to phone).
    /// </summary>
    public async Task SwitchToDeviceAsync(string mac)
    {
        var (fb, fn) = QcUltra2.Routing;
        var payload = QcUltra2.BuildRouting(mac);
        var pkt = BmapProtocol.Build(fb, fn, Op.Start, payload);
        var raw = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
        if (_debug) Console.WriteLine($"[bose] switched audio to {mac}");
    }

    /// <summary>
    /// Switch to a preset mode by name ("quiet", "aware", "immersion", "cinema").
    /// bmap: START [31.3] payload=[mode_index, announce_flag]
    /// No auth required for preset modes.
    /// </summary>
    public async Task SetModeAsync(string name, bool announce = false)
    {
        if (!QcUltra2.ModeIndexByName.TryGetValue(name, out int idx))
            throw new ArgumentException(
                $"Unknown mode '{name}'. Valid: {string.Join(", ", QcUltra2.ModeIndexByName.Keys)}");

        var (fb, fn) = QcUltra2.CurrentMode;
        byte[] payload = new byte[] { (byte)idx, (byte)(announce ? 1 : 0) };
        var pkt = BmapProtocol.Build(fb, fn, Op.Start, payload);
        var raw = await _t.SendRecvAsync(pkt);
        var resp = BmapProtocol.Parse(raw);
        ThrowIfError(resp);
        if (_debug && resp is not null)
            Console.WriteLine($"[bose] set_mode response: {resp.Format()}");
        // bmap: expected response op=RESULT (6)
        if (resp?.Operator != Op.Result)
            Console.WriteLine($"[warn] unexpected response to SetMode: {resp?.Format()}");
    }

    /// <summary>
    /// Set noise cancellation level 0–10.
    /// Forces AutoCnc=false — if true the device ignores the explicit level.
    /// (Android implementation confirmed this behaviour.)
    /// bmap: GET [31.10] then SETGET [31.10] with new payload.
    /// </summary>
    public async Task SetCncLevelAsync(int level)
    {
        if (level is < 0 or > 10)
            throw new ArgumentOutOfRangeException(nameof(level), "CNC level must be 0–10");
        var s = await AudioSettingsAsync();
        await WriteAudioSettingsAsync(s with { CncLevel = level, AutoCnc = false });
    }

    /// <summary>
    /// Toggle ANC on or off.
    /// bmap: GET [31.10] then SETGET [31.10].
    /// </summary>
    public async Task SetAncAsync(bool enabled)
    {
        var s = await AudioSettingsAsync();
        await WriteAudioSettingsAsync(s with { AncToggle = enabled });
    }

    /// <summary>
    /// Set spatial audio mode.
    /// bmap: GET [31.10] then SETGET [31.10].
    /// </summary>
    public async Task SetSpatialAsync(SpatialMode mode)
    {
        var s = await AudioSettingsAsync();
        await WriteAudioSettingsAsync(s with { Spatial = mode });
    }

    // ── Low-level helpers ─────────────────────────────────────────────────────

    private async Task<BmapResponse> GetAsync(byte fblock, byte func)
    {
        var pkt  = BmapProtocol.Build(fblock, func, Op.Get);
        var raw  = await _t.SendRecvAsync(pkt);
        var resp = BmapProtocol.Parse(raw);
        ThrowIfError(resp);
        if (resp is null)
            throw new InvalidOperationException($"No response for GET [{fblock}.{func}]");
        if (_debug)
            Console.WriteLine($"[bose] GET [{fblock}.{func}]: {resp.Format()}");
        return resp;
    }

    private async Task WriteAudioSettingsAsync(AudioSettings settings)
    {
        var (fb, fn) = QcUltra2.AudioSettings;
        byte[] payload = QcUltra2.BuildAudioSettings(settings);
        var pkt  = BmapProtocol.Build(fb, fn, Op.SetGet, payload);
        var raw  = await _t.SendRecvAsync(pkt);
        var resp = BmapProtocol.Parse(raw);
        ThrowIfError(resp);
        if (_debug && resp is not null)
            Console.WriteLine($"[bose] SETGET [{fb}.{fn}]: {resp.Format()}");
    }

    private static void ThrowIfError(BmapResponse? resp)
    {
        if (resp?.Operator != Op.Error) return;
        byte code = resp.Payload.Length > 0 ? resp.Payload[0] : (byte)0;
        string name = BmapError.Name(code);
        throw new BoseProtocolException($"Device error: {name} ({resp.Format()})");
    }

    /// <summary>
    /// Raw RE dump: GET every known feature address and print hex payload.
    /// Use this to discover what the firmware actually returns after an update.
    /// bmap: GET for each [fblock.func] in the known address list.
    /// </summary>
    public async Task DumpAllAsync()
    {
        // ponytail: static list – add new addresses here as you discover them.
        var addresses = new (string label, byte fblock, byte func)[]
        {
            // fblock 0: DeviceIdentification
            ("firmware",             0,  5),
            ("serial_number",        0,  7),   // "085958M52930303AE"
            ("model_name",           0, 15),   // "Bose QC Ultra 2 HP"
            ("bt_address",           0,  6),   // own BT MAC (6 bytes)
            // fblock 1: Settings
            ("product_name",         1,  2),
            ("voice_prompts",        1,  3),
            ("cnc",                  1,  5),
            ("eq",                   1,  7),
            ("buttons",              1,  9),
            ("multipoint",           1, 10),
            ("sidetone",             1, 11),
            ("auto_pause",           1, 24),
            ("auto_answer",          1, 27),
            // fblock 2: Battery
            ("battery",              2,  2),
            ("charging",             2,  5),   // 0x00=not charging
            // fblock 4: DeviceManagement
            ("paired_devices",       4,  4),
            ("connected_host",       4,  9),   // MAC of currently connected BT host
            // fblock 5: AudioManagement
            ("source",               5,  1),
            ("volume",               5,  5),   // [max_steps, current_step]  e.g. 1f09=9/31
            ("audio_dsp_state",      5,  7),   // sequence counter, changes per BMAP write
            // fblock 31: AudioModes
            ("current_mode",         31,  3),
            // (31,4) default_mode removed in firmware 8.x — returns ERROR
            ("audio_settings",       31, 10),
            ("favorites",            31,  8),
            ("audio_modes_version",  31,  0),
            ("audio_modes_caps",     31,  2),
            ("audio_modes_features", 31, 11),
        };

        Console.WriteLine("─── BMAP raw GET dump ───────────────────────────────────");
        foreach (var (label, fb, fn) in addresses)
        {
            try
            {
                var pkt  = BmapProtocol.Build(fb, fn, Op.Get);
                var raw  = await _t.SendRecvAsync(pkt);
                var resp = BmapProtocol.Parse(raw);
                string hex = resp is not null
                    ? Convert.ToHexString(resp.Payload).ToLowerInvariant()
                    : "(no response)";
                string opTag = resp is not null ? Op.Name(resp.Operator) : "?";
                Console.WriteLine($"[{fb,2}.{fn,-2}] {label,-16} {opTag,-9} {hex}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{fb,2}.{fn,-2}] {label,-16} ERROR      {ex.Message}");
            }
        }

        // Also drain GetAll to see all mode configs raw
        Console.WriteLine("─── GetAllModes START [31.1] drain ─────────────────────");
        try
        {
            var pkt  = BmapProtocol.Build(31, 1, Op.Start);
            var raw  = await _t.SendRecvAsync(pkt, drain: true);
            foreach (var r in BmapProtocol.ParseAll(raw))
                Console.WriteLine($"[{r.FBlock,2}.{r.Func,-2}] {Op.Name(r.Operator),-9} {Convert.ToHexString(r.Payload).ToLowerInvariant()}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"GetAllModes ERROR: {ex.Message}");
        }
        Console.WriteLine("────────────────────────────────────────────────────────");
    }

    /// <summary>
    /// Read [2.2] SoC percent and [7.1] fixed hardware descriptor in one connection.
    /// Note: [7.1] = 2163 (0x0873) is CONSTANT across all SoC levels (confirmed at 90%, 80%,
    /// and lower). It does NOT track real-time battery state. Likely a rated-capacity or
    /// nominal-voltage constant in a device-specific encoding. Use [2.2] for SoC only.
    /// </summary>
    public async Task BatteryMetricAsync()
    {
        var r22 = await RawGet(2, 2);
        var r71 = await RawGet(7, 1);

        int pct = r22 != null && r22.Length > 0 ? r22[0] : -1;
        int val = r71 != null && r71.Length >= 2 ? (r71[0] << 8) | r71[1] : -1;

        Console.WriteLine($"[2.2] battery % = {pct}");
        Console.WriteLine($"[7.1] raw       = 0x{(r71 != null ? Convert.ToHexString(r71).ToLowerInvariant() : "??")}  = {val}");
        Console.WriteLine($"[7.1] is CONSTANT (confirmed across multiple SoC levels) — not a real-time metric.");
    }

    /// <summary>
    /// Send a raw BMAP hex packet and print all responses.
    /// Useful for probing unknown SETGET/START behaviour without auth.
    /// </summary>
    public async Task SendRawAsync(string hex)
    {
        var pkt = Convert.FromHexString(hex.Replace(" ", "").Replace("-", ""));
        Console.WriteLine($"TX: {Convert.ToHexString(pkt).ToLowerInvariant()}");
        var raw  = await _t.SendRecvAsync(pkt, drain: true);
        var resps = BmapProtocol.ParseAll(raw);
        if (resps.Count == 0)
            Console.WriteLine("(no parseable response)");
        foreach (var r in resps)
            Console.WriteLine($"RX: {r.Format()}  raw={Convert.ToHexString(r.Payload).ToLowerInvariant()}");
    }

    /// <summary>
    /// Set hardware volume step 0–31 via SETGET [5.5].
    /// Requires an active A2DP audio stream — throws BoseProtocolException(InvalidData) otherwise.
    /// No auth needed: SETGET confirmed unauthenticated (SET would need auth, code 0x05).
    /// ponytail: payload = 1 byte (step). Confirmed 2026-07-14 with active stream.
    /// </summary>
    public async Task SetVolumeLevelAsync(int step)
    {
        if (step is < 0 or > 31)
            throw new ArgumentOutOfRangeException(nameof(step), "Volume step must be 0–31");
        var pkt  = BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { (byte)step });
        var raw  = await _t.SendRecvAsync(pkt);
        ThrowIfError(BmapProtocol.Parse(raw));
    }

    /// <summary>
    /// Probe volume [5.5]: test whether GET/SETGET work and with which payload format.
    /// Tries multiple variants in a single connection and reports which succeed.
    /// </summary>
    public async Task ProbeVolumeAsync()
    {
        Console.WriteLine("─── Volume [5.5] probe ──────────────────────────────────");

        // 1. GET with empty payload (standard)
        await Probe("GET  [5.5] empty payload",   BmapProtocol.Build(5, 5, Op.Get));

        // 2. GET with 1-byte payload 0x00 (some funcs need a sub-command)
        await Probe("GET  [5.5] payload=00",       BmapProtocol.Build(5, 5, Op.Get,  new byte[] { 0x00 }));

        // 3. GET with 1-byte payload 0x01
        await Probe("GET  [5.5] payload=01",       BmapProtocol.Build(5, 5, Op.Get,  new byte[] { 0x01 }));

        // 4. SETGET 1-byte: just the target step
        await Probe("SETGET [5.5] [0x0a]",         BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { 0x0a }));

        // 5. SETGET 2-byte: [max_steps, target_step] (mirrors GET response format)
        await Probe("SETGET [5.5] [1f 0a]",        BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { 0x1f, 0x0a }));

        // 6. SETGET 2-byte reversed: [target_step, max_steps]
        await Probe("SETGET [5.5] [0a 1f]",        BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { 0x0a, 0x1f }));

        // 7. SET (op 0) — probably needs auth, but worth seeing the error code
        await Probe("SET   [5.5] [0x0a] (needs auth?)", BmapProtocol.Build(5, 5, Op.Set, new byte[] { 0x0a }));

        // 8. Read back whatever state [5.5] is in now
        await Probe("GET  [5.5] readback",         BmapProtocol.Build(5, 5, Op.Get));

        Console.WriteLine("────────────────────────────────────────────────────────");
    }

    private async Task Probe(string label, byte[] pkt)
    {
        try
        {
            var raw  = await _t.SendRecvAsync(pkt);
            var resp = BmapProtocol.Parse(raw);
            string result = resp is null ? "(no response)"
                : $"{Op.Name(resp.Operator)}: {Convert.ToHexString(resp.Payload).ToLowerInvariant()}";
            Console.WriteLine($"  {label,-40} → {result}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  {label,-40} → EXCEPTION: {ex.Message}");
        }
    }

    /// <summary>
    /// Stream-dependent probe: test unresolved addresses while audio is playing.
    /// Run with --probe-stream while A2DP stream is active.
    /// </summary>
    public async Task ProbeStreamAsync()
    {
        Console.WriteLine("─── Stream probe (run with active audio) ───────────────");

        // ── 1. Volume change impact on [5.7] and [5.13] ─────────────────────
        Console.WriteLine("\n[5.5/5.7/5.13] Volume change impact:");
        var vol0 = await RawGet(5, 5);
        var s7_0 = await RawGet(5, 7);
        var s13_0= await RawGet(5, 13);
        Console.WriteLine($"  Before:  vol={vol0}  [5.7]={s7_0}  [5.13]={s13_0}");

        // Bump volume +2 steps
        int curStep = vol0.Length >= 2 ? vol0[1] : 10;
        int newStep = Math.Min(curStep + 2, 31);
        await _t.SendRecvAsync(BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { (byte)newStep }));
        await Task.Delay(400);

        var vol1 = await RawGet(5, 5);
        var s7_1 = await RawGet(5, 7);
        var s13_1= await RawGet(5, 13);
        Console.WriteLine($"  After+2: vol={vol1}  [5.7]={s7_1}  [5.13]={s13_1}");

        // Restore
        await _t.SendRecvAsync(BmapProtocol.Build(5, 5, Op.SetGet, new byte[] { (byte)curStep }));
        await Task.Delay(300);
        Console.WriteLine($"  Restored to step {curStep}");

        // Diff
        if (s7_0 != null && s7_1 != null)
            Console.WriteLine($"  [5.7]  delta: {Diff(s7_0, s7_1)}");
        if (s13_0 != null && s13_1 != null)
            Console.WriteLine($"  [5.13] delta: {Diff(s13_0, s13_1)}");

        // ── 2. [5.13] SETGET — is it writable? ──────────────────────────────
        Console.WriteLine("\n[5.13] SETGET test (can we write DSP state?):");
        if (s13_0 != null)
        {
            await Probe("SETGET [5.13] echo-back (same payload)",
                BmapProtocol.Build(5, 13, Op.SetGet, s13_0));
            // Try minimal 1-byte payload
            await Probe("SETGET [5.13] payload=00",
                BmapProtocol.Build(5, 13, Op.SetGet, new byte[] { 0x00 }));
        }

        // ── 3. [5.17] — 96-byte DSP matrix ──────────────────────────────────
        Console.WriteLine("\n[5.17] DSP matrix (96 bytes):");
        var s17 = await RawGet(5, 17);
        if (s17 != null)
        {
            Console.WriteLine($"  Length: {s17.Length} bytes");
            Console.WriteLine($"  First 16: {Convert.ToHexString(s17[..Math.Min(16, s17.Length)]).ToLowerInvariant()}");
            Console.WriteLine($"  Last  16: {Convert.ToHexString(s17[Math.Max(0, s17.Length-16)..]).ToLowerInvariant()}");
            await Probe("SETGET [5.17] echo-back", BmapProtocol.Build(5, 17, Op.SetGet, s17));
        }

        // ── 4. [7.1] — battery metric ─────────────────────────────────────
        Console.WriteLine("\n[7.1] Battery metric:");
        var b2 = await RawGet(2, 2);   // known percent
        var b71 = await RawGet(7, 1);
        if (b2 != null) Console.WriteLine($"  [2.2] battery % = {b2[0]}");
        if (b71 != null)
        {
            int val = (b71[0] << 8) | b71[1];
            Console.WriteLine($"  [7.1] raw=0x{Convert.ToHexString(b71).ToLowerInvariant()} = {val}");
            Console.WriteLine($"  Candidates: {val} min = {val/60}h{val%60}m  |  {val} mAh  |  {val*10} mW");
        }

        // ── 5. Fblock 3 — unknown block, scan 0..30 ──────────────────────
        Console.WriteLine("\n[3.x] Fblock 3 full scan (0-30):");
        for (byte fn = 0; fn <= 30; fn++)
        {
            var r = await RawGetQuiet(3, fn);
            if (r != null)
                Console.WriteLine($"  [3.{fn,-2}] STATUS {Convert.ToHexString(r).ToLowerInvariant()}");
        }

        // ── 6. Fblock 8 — partial access ─────────────────────────────────
        Console.WriteLine("\n[8.x] Fblock 8 accessible funcs:");
        for (byte fn = 0; fn <= 20; fn++)
        {
            var pkt  = BmapProtocol.Build(8, fn, Op.Get);
            var raw  = await _t.SendRecvAsync(pkt, timeoutMs: 400);
            var resp = BmapProtocol.Parse(raw);
            if (resp?.Operator == Op.Status)
                Console.WriteLine($"  [8.{fn,-2}] STATUS {Convert.ToHexString(resp.Payload).ToLowerInvariant()}");
        }

        // ── 7. [0.12] session token — stays same in session? ─────────────
        Console.WriteLine("\n[0.12] Session token (should stay stable in one connection):");
        var tok1 = await RawGet(0, 12);
        await Task.Delay(500);
        var tok2 = await RawGet(0, 12);
        Console.WriteLine($"  Read 1: {(tok1 != null ? Convert.ToHexString(tok1).ToLowerInvariant() : "null")}");
        Console.WriteLine($"  Read 2: {(tok2 != null ? Convert.ToHexString(tok2).ToLowerInvariant() : "null")}");
        Console.WriteLine($"  Stable: {tok1 != null && tok2 != null && Convert.ToHexString(tok1) == Convert.ToHexString(tok2)}");

        Console.WriteLine("\n────────────────────────────────────────────────────────");
    }

    private async Task<byte[]?> RawGet(byte fb, byte fn)
    {
        try
        {
            var raw  = await _t.SendRecvAsync(BmapProtocol.Build(fb, fn, Op.Get));
            var resp = BmapProtocol.Parse(raw);
            return resp?.Operator == Op.Status ? resp.Payload : null;
        }
        catch { return null; }
    }

    private async Task<byte[]?> RawGetQuiet(byte fb, byte fn)
    {
        try
        {
            var raw  = await _t.SendRecvAsync(BmapProtocol.Build(fb, fn, Op.Get), timeoutMs: 400);
            var resp = BmapProtocol.Parse(raw);
            return resp?.Operator == Op.Status ? resp.Payload : null;
        }
        catch { return null; }
    }

    private static string Diff(byte[] a, byte[] b)
    {
        var diffs = new List<string>();
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
            if (a[i] != b[i]) diffs.Add($"[{i}]: {a[i]:x2}→{b[i]:x2}");
        return diffs.Count == 0 ? "(no change)" : string.Join(", ", diffs);
    }

    /// <summary>
    /// Probe scan: try GET on every [fblock.func] in the given ranges and
    /// report which ones answer with STATUS (not ERROR / silence).
    /// Use this to discover unknown BMAP addresses after a firmware update.
    /// ponytail: O(fblocks×funcs) round-trips; ~200 probes take ~30 s on RFCOMM.
    /// </summary>
    public async Task ScanAsync(
        byte[]? fblocks = null,
        byte funcMax   = 20,
        int   timeoutMs = 400)
    {
        fblocks ??= new byte[] { 0,1,2,3,4,5,6,7,8,9,10,31 };

        Console.WriteLine("─── BMAP probe scan (GET on all [fblock.func]) ──────────");
        Console.WriteLine($"    fblocks={string.Join(",", fblocks)}  funcs=0..{funcMax}  timeout={timeoutMs}ms");
        Console.WriteLine();

        foreach (byte fb in fblocks)
        {
            for (byte fn = 0; fn <= funcMax; fn++)
            {
                try
                {
                    var pkt  = BmapProtocol.Build(fb, fn, Op.Get);
                    var raw  = await _t.SendRecvAsync(pkt, timeoutMs: timeoutMs);
                    var resp = BmapProtocol.Parse(raw);
                    if (resp is null) continue;

                    string tag = resp.Operator switch
                    {
                        Op.Status     => "STATUS  ",
                        Op.Error      => "ERROR   ",
                        Op.Result     => "RESULT  ",
                        Op.Processing => "PROCESS ",
                        _             => $"op{resp.Operator}     ",
                    };
                    string hex = Convert.ToHexString(resp.Payload).ToLowerInvariant();

                    // Highlight STATUS responses (these are the interesting ones)
                    if (resp.Operator == Op.Status)
                        Console.WriteLine($"  [{fb,2}.{fn,-2}] {tag} {hex}");
                    else
                        Console.WriteLine($"  [{fb,2}.{fn,-2}] {tag} {hex}  ← not STATUS");
                }
                catch (TimeoutException)
                {
                    // No response — address not supported, skip silently
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  [{fb,2}.{fn,-2}] EXCEPTION {ex.Message}");
                }
            }
        }
        Console.WriteLine("────────────────────────────────────────────────────────");
    }

    public async ValueTask DisposeAsync() => await _transport.DisposeAsync();
}

/// <summary>Thrown when the device returns a BMAP ERROR response.</summary>
public sealed class BoseProtocolException : Exception
{
    public BoseProtocolException(string message) : base(message) { }
}
