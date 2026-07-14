/*
 * MainActivity.kt – Android UI for bosectl.
 */
package net.quietrebellion

import android.Manifest
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothManager
import android.content.ComponentName
import android.content.Intent
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.util.Log
import android.view.Menu
import android.view.MenuItem
import android.view.View
import android.widget.RadioButton
import android.widget.SeekBar
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.appcompat.app.AppCompatDelegate
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import net.quietrebellion.databinding.ActivityMainBinding

class MainActivity : AppCompatActivity() {

    private lateinit var b: ActivityMainBinding

    // ── Service binding ───────────────────────────────────────────────────────

    private var boseService: QuietRebellionService? = null
    private val serviceConn = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName, binder: IBinder) {
            boseService = (binder as QuietRebellionService.LocalBinder).service
            boseService?.clientBound = true
            val existingConn = boseService?.conn
            if (existingConn != null) {
                // Back from background – service already has a live connection
                lifecycleScope.launch { fetchAndRefresh(existingConn, b.tvDeviceName.text.toString()) }
            } else {
                ensurePermissionsThenConnect()
            }
            // ponytail: polls every 10s while app is open; ceiling: ~10s staleness.
            // Gerät sendet keine unsolicited STATUS-Pakete bei Knopfdruck (getestet 2026-07-14).
            pollJob = lifecycleScope.launch {
                while (true) {
                    delay(10_000)
                    if (conn != null) fetchAndRefresh()
                }
            }
        }
        override fun onServiceDisconnected(name: ComponentName) { boseService = null }
    }

    // conn delegates to service; falls back to null if no service yet
    private val conn: BoseConnection? get() = boseService?.conn

    // ── Bluetooth adapter (set once in connect()) ─────────────────────────────
    private var btAdapter: BluetoothAdapter? = null

    // ── Cached state ──────────────────────────────────────────────────────────
    private var modeNames: Map<Int, String> = QcUltra2.MODE_NAMES
    private var currentModeIndex = -1
    private var audioSettings    = AudioSettings(0, true, SpatialMode.Off, false, false) // pre-fetch placeholder; overwritten by device state
    private var eqBands          = listOf<EqBand>()
    private var sidetone         = 0
    private var multipoint       = false
    private var voicePromptsOn   = false
    private var favorites        = setOf<Int>()
    private var favoritesTotalModes = 11
    private var pairedMacs       = listOf<String>()
    private var activeMac: String? = null
    private var volumeStep: Int? = null  // null = no active stream

    // Guards against re-entrant UI updates triggering command sends
    private var updatingUi = false

    // ── Permission launcher ───────────────────────────────────────────────────
    private var pollJob: Job? = null
    private val permLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { grants ->
        if (grants.values.all { it }) connect()
        else setStatus("Bluetooth permission required")
    }

    // ─────────────────────────────────────────────────────────────────────────

    override fun onCreate(savedInstanceState: Bundle?) {
        applyThemePref()
        super.onCreate(savedInstanceState)
        b = ActivityMainBinding.inflate(layoutInflater)
        setContentView(b.root)
        setSupportActionBar(b.toolbar)
        wireListeners()
        // Start service; binding happens in onStart (paired with onStop unbind)
        val svcIntent = Intent(this, QuietRebellionService::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O)
            startForegroundService(svcIntent) else startService(svcIntent)
        requestNotificationPermission()
    }

    override fun onStop() {
        super.onStop()
        pollJob?.cancel(); pollJob = null
        boseService?.clientBound = false
        // Unbind but keep service running in background
        try { unbindService(serviceConn) } catch (_: Exception) {}
        boseService = null
    }

    override fun onStart() {
        super.onStart()
        val svcIntent = Intent(this, QuietRebellionService::class.java)
        bindService(svcIntent, serviceConn, BIND_AUTO_CREATE)
    }

    override fun onDestroy() {
        super.onDestroy()
        // Don't close conn – service owns it
    }

    private fun requestNotificationPermission() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (checkSelfPermission(android.Manifest.permission.POST_NOTIFICATIONS)
                != PackageManager.PERMISSION_GRANTED) {
                requestPermissions(arrayOf(android.Manifest.permission.POST_NOTIFICATIONS), 99)
            }
        }
    }

    // ── Theme toggle ──────────────────────────────────────────────────────────

    private fun applyThemePref() {
        val mode = getSharedPreferences("prefs", MODE_PRIVATE)
            .getInt("night_mode", AppCompatDelegate.MODE_NIGHT_FOLLOW_SYSTEM)
        AppCompatDelegate.setDefaultNightMode(mode)
    }

    private fun toggleTheme() {
        val isDark = AppCompatDelegate.getDefaultNightMode() == AppCompatDelegate.MODE_NIGHT_YES
        val newMode = if (isDark) AppCompatDelegate.MODE_NIGHT_NO else AppCompatDelegate.MODE_NIGHT_YES
        getSharedPreferences("prefs", MODE_PRIVATE).edit().putInt("night_mode", newMode).apply()
        AppCompatDelegate.setDefaultNightMode(newMode)
        recreate()
    }

    override fun onCreateOptionsMenu(menu: Menu): Boolean {
        menuInflater.inflate(R.menu.menu_main, menu)
        val isDark = AppCompatDelegate.getDefaultNightMode() == AppCompatDelegate.MODE_NIGHT_YES
        val iconRes = if (isDark) R.drawable.ic_sun else R.drawable.ic_moon
        menu.findItem(R.id.action_theme)?.setIcon(iconRes)
        return true
    }

    override fun onOptionsItemSelected(item: MenuItem): Boolean {
        if (item.itemId == R.id.action_theme) { toggleTheme(); return true }
        return super.onOptionsItemSelected(item)
    }

    // ── Connection lifecycle ──────────────────────────────────────────────────

    private fun ensurePermissionsThenConnect() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            val needed = arrayOf(Manifest.permission.BLUETOOTH_CONNECT)
                .filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
                .toTypedArray()
            if (needed.isNotEmpty()) { permLauncher.launch(needed); return }
        }
        connect()
    }

    @android.annotation.SuppressLint("MissingPermission")
    private fun connect() {
        val adapter = (getSystemService(BLUETOOTH_SERVICE) as BluetoothManager).adapter
            ?: return setStatus("Bluetooth not available")
        btAdapter = adapter

        val devices = try {
            DeviceDiscovery.bondedDevices(adapter)
        } catch (e: SecurityException) {
            ensurePermissionsThenConnect(); return
        }
        if (devices.isEmpty()) return setStatus("No paired Bluetooth devices found")

        val lastMac = getSharedPreferences("prefs", MODE_PRIVATE).getString("last_mac", null)
        val preferred = lastMac?.let { mac -> devices.firstOrNull { it.address == mac } }

        if (preferred != null) {
            connectTo(preferred)
        } else if (devices.size == 1) {
            connectTo(devices[0])
        } else {
            val names = devices.map { it.name ?: it.address }.toTypedArray()
            AlertDialog.Builder(this)
                .setTitle("Select device")
                .setItems(names) { _, i -> connectTo(devices[i]) }
                .show()
        }
    }

    @android.annotation.SuppressLint("MissingPermission")
    private fun connectTo(device: android.bluetooth.BluetoothDevice) {
        lifecycleScope.launch {
            try {
                    setStatus("Connecting to ${device.name}…")
                    boseService?.detach()

                    val transport = BluetoothTransport.connectDirect(device)
                    val connection = BoseConnection(transport)
                Log.d("BoseCtl", "Socket connected to ${device.name}")

                getSharedPreferences("prefs", MODE_PRIVATE).edit()
                    .putString("last_mac", device.address).apply()


                b.tvDeviceName.text = device.name
                fetchAndRefresh(connection, device.name)
            } catch (e: Exception) {
                Log.e("BoseCtl", "Connection failed: ${e::class.simpleName}: ${e.message}", e)
                setStatus("Error: ${e.message}")
            }
        }
    }

    private suspend fun fetchAndRefresh(
        connection: BoseConnection? = conn,
        deviceName: String = b.tvDeviceName.text.toString(),
    ) {
        val c = connection ?: return
        try {
            modeNames        = c.allModeNames()
            currentModeIndex = c.modeIndex()
            audioSettings    = c.audioSettings()
            eqBands          = c.eq()
            sidetone         = c.sidetone()
            multipoint       = c.multipoint()
            voicePromptsOn   = try { c.voicePrompts().first } catch (_: Exception) { false }
            volumeStep       = try { c.volume()?.first } catch (_: Exception) { null }
            val (favSet, favTotal) = try { c.favorites() } catch (_: Exception) { setOf<Int>() to 11 }
            favorites           = favSet
            favoritesTotalModes = favTotal
            val battery      = c.battery()
            val charging     = c.chargingState()
            val firmware     = try { c.firmware() } catch (_: Exception) { "" }

            val chargingIcon = if (charging == true) " ⚡" else ""
            b.tvBattery.text  = "Battery: $battery%$chargingIcon"
            b.tvFirmware.text = if (firmware.isNotEmpty()) "Firmware: $firmware" else ""
            setStatus("Connected")

            try {
                val (_, mac) = c.source()
                activeMac  = mac
                pairedMacs = c.pairedDeviceMacs()
            } catch (_: Exception) { }

            // Attach to service so it keeps running in background
            boseService?.attach(c, deviceName, battery, currentModeIndex,
                modeNames, audioSettings.ancToggle)

            updateUi()
        } catch (e: Exception) {
            setStatus("Fetch error: ${e.message}")
        }
    }

    // ── UI population ─────────────────────────────────────────────────────────

    private fun updateUi() {
        updatingUi = true
        try {
            populateModes()
            applyCnc()
            applySpatial()
            b.swWindBlock.isChecked = audioSettings.windBlock
            applyEq()
            applySidetone()
            b.swMultipoint.isChecked = multipoint
            b.swVoicePrompts.isChecked = voicePromptsOn
            applyVolume()
            applyPairedDevices()
        } finally {
            updatingUi = false
        }
    }

    private fun populateModes() {
        b.rgModes.removeAllViews()
        modeNames.entries.sortedBy { it.key }
            .filter { (_, name) -> name.lowercase() != "none" }
            .forEach { (idx, name) ->
                val isFav = idx in favorites
                val rb = RadioButton(this).apply {
                    id   = View.generateViewId()
                    text = (if (isFav) "★ " else "") + name.replaceFirstChar { it.uppercaseChar() }
                    tag  = idx
                    if (idx == currentModeIndex) isChecked = true
                    setOnLongClickListener {
                        val newFavs = if (isFav) favorites - idx else favorites + idx
                        sendCmd {
                            conn!!.setFavorites(newFavs, favoritesTotalModes)
                            favorites = newFavs
                            runOnUiThread { populateModes() }
                        }
                        true
                    }
                }
                b.rgModes.addView(rb)
            }
    }

    private fun applyCnc() {
        val lvl = audioSettings.cncLevel
        b.sbCnc.progress = lvl
        b.tvCncLevel.text = when (lvl) {
            0  -> "CNC Level: 0  (max ANC)"
            10 -> "CNC Level: 10  (max Aware)"
            else -> "CNC Level: $lvl"
        }
        b.swAutoCnc.isChecked = audioSettings.autoCnc
        b.sbCnc.isEnabled = !audioSettings.autoCnc
    }

    private fun applySpatial() {
        val rb = when (audioSettings.spatial) {
            SpatialMode.Off  -> b.rbSpatialOff
            SpatialMode.Room -> b.rbSpatialRoom
            SpatialMode.Head -> b.rbSpatialHead
        }
        b.rgSpatial.check(rb.id)
    }

    private fun applyEq() {
        for (band in eqBands) {
            val name = when (band.bandId) { 0 -> "Bass"; 1 -> "Mid"; else -> "Treble" }
            val tv   = when (band.bandId) { 0 -> b.tvBassVal; 1 -> b.tvMidVal; else -> b.tvTrebleVal }
            tv.text  = "$name: %+d dB".format(band.current)
            b.eqCurveView.setBand(band.bandId, band.current, band.minVal, band.maxVal)
        }
    }

    private fun applySidetone() {
        val rbId = when (sidetone) {
            1    -> b.rbSidetoneHigh.id
            2    -> b.rbSidetoneMedium.id
            3    -> b.rbSidetoneLow.id
            else -> b.rbSidetoneOff.id
        }
        b.rgSidetone.check(rbId)
    }

    private fun applyVolume() {
        val step = volumeStep
        if (step != null) {
            b.tvVolumeLevel.text = "Volume: $step/31"
            b.sbVolume.progress  = step
            b.sbVolume.isEnabled = true
        } else {
            b.tvVolumeLevel.text = "Volume: — (start audio stream)"
            b.sbVolume.isEnabled = false
        }
    }

    private fun applyPairedDevices() {
        val show = multipoint && pairedMacs.isNotEmpty()
        b.tvPairedDevicesLabel.visibility = if (show) View.VISIBLE else View.GONE
        b.rgPairedDevices.visibility      = if (show) View.VISIBLE else View.GONE
        if (!show) return

        b.rgPairedDevices.removeAllViews()
        pairedMacs.forEach { mac ->
            // ponytail: name only available if mac is bonded on this Android device; falls back to shortened MAC
            @android.annotation.SuppressLint("MissingPermission")
            val label = btAdapter?.getRemoteDevice(mac)?.name?.takeIf { it.isNotBlank() } ?: shortenMac(mac)
            val rb = RadioButton(this).apply {
                id   = View.generateViewId()
                text = label
                tag  = mac
                if (mac.equals(activeMac, ignoreCase = true)) isChecked = true
            }
            b.rgPairedDevices.addView(rb)
        }
    }

    // ── Wire UI listeners ─────────────────────────────────────────────────────

    private fun wireListeners() {
        b.btnReconnect.setOnClickListener { ensurePermissionsThenConnect() }

        b.toolbar.setOnMenuItemClickListener { item ->
            if (item.itemId == R.id.action_theme) { toggleTheme(); true } else false
        }

        b.btnRename.setOnClickListener {
            val cur = b.tvDeviceName.text.toString()
            val input = android.widget.EditText(this).apply { setText(cur) }
            AlertDialog.Builder(this)
                .setTitle("Rename Device")
                .setView(input)
                .setPositiveButton("OK") { _, _ ->
                    val newName = input.text.toString().trim()
                    if (newName.isNotEmpty() && newName != cur) sendCmd {
                        conn!!.setDeviceName(newName)
                        b.tvDeviceName.text = newName
                    }
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        b.rgModes.setOnCheckedChangeListener { group, checkedId ->
            if (updatingUi) return@setOnCheckedChangeListener
            val idx = group.findViewById<RadioButton>(checkedId)?.tag as? Int ?: return@setOnCheckedChangeListener
            sendCmd {
                conn!!.setModeByIndex(idx)
                currentModeIndex = idx
            }
        }

        b.sbCnc.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar, progress: Int, fromUser: Boolean) {
                if (!fromUser || updatingUi) return
                audioSettings = audioSettings.copy(cncLevel = progress)
                applyCnc()
            }
            override fun onStartTrackingTouch(sb: SeekBar) = Unit
            override fun onStopTrackingTouch(sb: SeekBar) {
                if (updatingUi) return
                sendCmd { conn!!.setCncLevel(audioSettings.cncLevel) }
            }
        })

        b.rgSpatial.setOnCheckedChangeListener { _, checkedId ->
            if (updatingUi) return@setOnCheckedChangeListener
            val mode = when (checkedId) {
                b.rbSpatialRoom.id -> SpatialMode.Room
                b.rbSpatialHead.id -> SpatialMode.Head
                else               -> SpatialMode.Off
            }
            sendCmd { conn!!.setSpatial(mode); audioSettings = audioSettings.copy(spatial = mode) }
        }

        b.swWindBlock.setOnCheckedChangeListener { _, checked ->
            if (updatingUi) return@setOnCheckedChangeListener
            sendCmd { conn!!.setWindBlock(checked); audioSettings = audioSettings.copy(windBlock = checked) }
        }

        b.swAutoCnc.setOnCheckedChangeListener { _, checked ->
            if (updatingUi) return@setOnCheckedChangeListener
            sendCmd {
                val s = audioSettings.copy(autoCnc = checked)
                conn!!.writeAudioSettings(s)
                audioSettings = s
                runOnUiThread { b.sbCnc.isEnabled = !checked }
            }
        }

        b.eqCurveView.onBandChanged = { bandId, value ->
            val name = when (bandId) { 0 -> "Bass"; 1 -> "Mid"; else -> "Treble" }
            val tv   = when (bandId) { 0 -> b.tvBassVal; 1 -> b.tvMidVal; else -> b.tvTrebleVal }
            tv.text  = "$name: %+d dB".format(value)
        }
        b.eqCurveView.onBandReleased = { bandId, value ->
            sendCmd { conn!!.setEqBand(bandId, value) }
            eqBands = eqBands.map { if (it.bandId == bandId) it.copy(current = value) else it }
        }

        b.rgSidetone.setOnCheckedChangeListener { _, checkedId ->
            if (updatingUi) return@setOnCheckedChangeListener
            val level = when (checkedId) {
                b.rbSidetoneHigh.id   -> 1
                b.rbSidetoneMedium.id -> 2
                b.rbSidetoneLow.id    -> 3
                else                  -> 0
            }
            sendCmd { conn!!.setSidetone(level); sidetone = level }
        }

        b.swMultipoint.setOnCheckedChangeListener { _, checked ->
            if (updatingUi) return@setOnCheckedChangeListener
            sendCmd {
                conn!!.setMultipoint(checked)
                multipoint = checked
                applyPairedDevices()
            }
        }

        // ponytail: voice prompts SETGET is a no-op in fw 8.x — switch is disabled in layout.
        // b.swVoicePrompts listener removed until firmware reinstates the feature.

        b.sbVolume.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar, progress: Int, fromUser: Boolean) {
                if (!fromUser || updatingUi) return
                b.tvVolumeLevel.text = "Volume: $progress/31"
            }
            override fun onStartTrackingTouch(sb: SeekBar) = Unit
            override fun onStopTrackingTouch(sb: SeekBar) {
                if (updatingUi) return
                val step = sb.progress
                sendCmd {
                    conn!!.setVolume(step)
                    volumeStep = step
                }
            }
        })

        b.rgPairedDevices.setOnCheckedChangeListener { group, checkedId ->
            if (updatingUi) return@setOnCheckedChangeListener
            val mac = group.findViewById<RadioButton>(checkedId)?.tag as? String ?: return@setOnCheckedChangeListener
            sendCmd { conn!!.switchToDevice(mac); activeMac = mac }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────


    /** Run a suspending BMAP command, show error toast on failure. */
    private fun sendCmd(block: suspend () -> Unit) {
        if (conn == null) { Toast.makeText(this, "Not connected", Toast.LENGTH_SHORT).show(); return }
        lifecycleScope.launch {
            try { block() }
            catch (e: Exception) {
                Toast.makeText(this@MainActivity, e.message ?: "Error", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun setStatus(msg: String) { b.tvStatus.text = msg }

    private fun shortenMac(mac: String): String {
        val parts = mac.split(":")
        return if (parts.size >= 3) "…" + parts.takeLast(3).joinToString(":") else mac
    }
}
