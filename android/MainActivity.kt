package com.nexs.link

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Intent
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.graphics.drawable.RippleDrawable
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.PersistableBundle
import android.os.PowerManager
import android.os.SystemClock
import android.provider.Settings
import android.view.Gravity
import android.view.View
import android.view.WindowInsets
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.CompoundButton
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import com.google.zxing.BarcodeFormat
import com.google.zxing.EncodeHintType
import com.google.zxing.WriterException
import com.google.zxing.qrcode.QRCodeWriter
import com.nexs.link.Ui.dot
import com.nexs.link.Ui.dp
import com.nexs.link.Ui.shape
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketException
import java.net.UnknownHostException
import java.security.GeneralSecurityException
import java.util.EnumMap
import java.util.Locale
import kotlin.concurrent.thread

/**
 * One screen in four tabs. «Conectar» leads with the link's state (what to do on the PC, speed),
 * then the two ways a PC really connects, Cable USB and Wi-Fi Direct, as two big cards. Picking
 * one does everything else: NexS creates the network, starts the link and finds the PC there.
 */
class MainActivity : Activity() {
    private lateinit var prefs: SharedPreferences
    private lateinit var statusDot: View
    private lateinit var bannerState: TextView
    private lateinit var bannerText: TextView
    private lateinit var copyPassword: Button
    private lateinit var session: SessionView
    private lateinit var traffic: TextView
    private val modeCards = mutableMapOf<String, LinearLayout>()
    private val modeSummaries = mutableMapOf<String, TextView>()
    private lateinit var vpnOn: CompoundButton
    private lateinit var vpnShare: CompoundButton
    private lateinit var vpnFallback: CompoundButton
    private lateinit var vpnSummary: TextView
    private lateinit var vpnServer: TextView
    private lateinit var vpnSitesSummary: TextView
    private lateinit var balance: CompoundButton
    private lateinit var background: CompoundButton
    private lateinit var manualPanel: LinearLayout
    private lateinit var addresses: Spinner
    private lateinit var manualToggle: Button
    private lateinit var copyCode: Button
    private lateinit var deviceList: LinearLayout
    private lateinit var direct: DirectGroup

    private var mode: String? = null // the chosen mode, kept across launches
    private var beforeHotspot: MutableSet<String> = HashSet()
    private var discovery: DatagramSocket? = null
    private var pending: NearbyPc? = null
    private var pc: NearbyPc? = null
    private var connected = false
    private val main = Handler(Looper.getMainLooper())

    private val expire = Runnable { pc = null; render() }
    private val update = Runnable { render() }
    private var ticks = 0
    private val tick = object : Runnable {
        override fun run() {
            session.update(UsbService.proxy)
            val active = UsbService.proxy?.connected() == true
            if (active != connected) { connected = active; render() }
            val networks = UsbService.networks
            traffic.visibility = if (networks == null) View.GONE else View.VISIBLE
            if (networks != null) traffic.text = if (networks.useSystem()) "Suma de Wi-Fi y datos en pausa: VPN activa o una red sin internet" else networks.pool.summary()
            if (mode != null && UsbService.code == null) ensureLink() // network came up: start the link
            renderDevices()
            renderVpn()
            if (mode == DIRECT && ++ticks % 10 == 0) direct.check() // every 15 s
            main.postDelayed(this, 1500)
        }
    }

    // ---- view helpers ----

    private fun label(parent: LinearLayout, text: String, size: Int, color: Int) = TextView(this).also {
        it.text = text
        it.setTextColor(color)
        it.textSize = size.toFloat()
        parent.addView(it)
    }

    private fun ripple(content: android.graphics.drawable.Drawable?, mask: android.graphics.drawable.Drawable?) =
        RippleDrawable(ColorStateList.valueOf(0x22ffffff), content, mask)

    /** A section title and the rounded card its rows go in. */
    private fun section(list: LinearLayout, title: String): LinearLayout {
        val header = label(list, title, 14, Ui.ACCENT)
        header.typeface = Ui.MEDIUM
        header.setPadding(dp(20), dp(24), dp(20), dp(8))
        if (Build.VERSION.SDK_INT >= 28) header.isAccessibilityHeading = true // TalkBack can jump between sections
        return group(list)
    }

    private fun group(list: LinearLayout) = LinearLayout(this).also {
        it.orientation = LinearLayout.VERTICAL
        it.background = shape(Ui.SURFACE, 24)
        it.clipToOutline = true
        list.addView(it, LinearLayout.LayoutParams(-1, -2).apply { setMargins(dp(12), 0, dp(12), dp(4)) })
    }

    /** A settings row: icon, title, summary and a switch. The whole row is the target. */
    private fun row(list: LinearLayout, title: String, summary: String, icon: Int?, click: () -> Unit): CompoundButton {
        if (list.childCount > 0 && list.getChildAt(list.childCount - 1).tag == "row") {
            list.addView(View(this).apply { setBackgroundColor(Ui.OUTLINE) },
                LinearLayout.LayoutParams(-1, 1).apply { leftMargin = dp(if (icon != null) 60 else 20) })
        }
        val row = LinearLayout(this)
        row.tag = "row"
        row.gravity = Gravity.CENTER_VERTICAL
        row.setPadding(dp(20), dp(14), dp(16), dp(14))
        row.minimumHeight = dp(72)
        row.background = ripple(null, shape(0xffffffff.toInt(), 0))
        if (icon != null) { // Fluent UI System Icons (MIT, Microsoft), tinted to the theme
            row.addView(ImageView(this).apply {
                setImageResource(icon)
                imageTintList = ColorStateList.valueOf(Ui.ACCENT)
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            }, LinearLayout.LayoutParams(dp(24), dp(24)).apply { rightMargin = dp(16) })
        }
        val texts = LinearLayout(this)
        texts.tag = "texts"
        texts.orientation = LinearLayout.VERTICAL
        label(texts, title, 16, Ui.TEXT).typeface = Ui.MEDIUM
        label(texts, summary, 14, Ui.MUTED).setPadding(0, dp(2), 0, 0)
        row.addView(texts, LinearLayout.LayoutParams(0, -2, 1f))
        @Suppress("UseSwitchCompatOrMaterialCode")
        val box = Switch(this)
        box.tag = "box"
        box.isClickable = false // the row handles the tap
        box.isFocusable = false
        box.setPadding(dp(12), 0, 0, 0)
        val states = arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf())
        box.thumbTintList = ColorStateList(states, intArrayOf(Ui.ON_ACCENT, 0xff938f99.toInt()))
        box.trackTintList = ColorStateList(states, intArrayOf(Ui.ACCENT, 0xff36343b.toInt()))
        box.importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        row.addView(box)
        row.setOnClickListener { click() }
        // TalkBack reads the row as one switch: title, summary and «activado / desactivado».
        row.accessibilityDelegate = object : View.AccessibilityDelegate() {
            override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
                super.onInitializeAccessibilityNodeInfo(host, info)
                info.className = Switch::class.java.name
                info.isCheckable = true
                info.isChecked = box.isChecked
            }
        }
        list.addView(row)
        return box
    }

    /** A row that opens something: no switch. Returns its summary to update later. */
    private fun link(list: LinearLayout, title: String, summary: String, icon: Int?, click: () -> Unit): TextView {
        row(list, title, summary, icon, click)
        val row = list.getChildAt(list.childCount - 1) as LinearLayout
        row.findViewWithTag<View>("box").visibility = View.GONE
        row.accessibilityDelegate = null
        return (row.findViewWithTag<LinearLayout>("texts")).getChildAt(1) as TextView
    }

    private fun summaryOf(list: LinearLayout) =
        (list.getChildAt(list.childCount - 1).findViewWithTag<LinearLayout>("texts")).getChildAt(1) as TextView

    private fun button(parent: LinearLayout, text: String, filled: Boolean = false) = Button(this).also {
        it.isAllCaps = false
        it.text = text
        it.setTextColor(if (filled) Ui.ON_ACCENT else Ui.ACCENT)
        it.typeface = Ui.MEDIUM
        it.stateListAnimator = null
        it.background = RippleDrawable(ColorStateList.valueOf(0x33ffffff), shape(if (filled) Ui.ACCENT else Ui.SURFACE_HIGH, 24), null)
        parent.addView(it, LinearLayout.LayoutParams(-1, dp(48)).apply { topMargin = dp(8) })
    }

    /**
     * One of the two ways to connect the PC: a big card with an icon, what it is, and a check when
     * chosen. Tapping the chosen one turns it off. TalkBack reads it as a radio button.
     */
    private fun modeCard(parent: LinearLayout, key: String, title: String, summary: String, icon: Int) {
        val card = LinearLayout(this)
        card.gravity = Gravity.CENTER_VERTICAL
        card.setPadding(dp(16), dp(16), dp(16), dp(16))
        card.minimumHeight = dp(88)
        val badge = ImageView(this).apply {
            setImageResource(icon)
            imageTintList = ColorStateList.valueOf(Ui.ACCENT)
            background = dot(Ui.soft(0x33))
            setPadding(dp(12), dp(12), dp(12), dp(12))
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        card.addView(badge, LinearLayout.LayoutParams(dp(48), dp(48)).apply { rightMargin = dp(16) })
        val texts = LinearLayout(this)
        texts.orientation = LinearLayout.VERTICAL
        label(texts, title, 18, Ui.TEXT).typeface = Ui.MEDIUM
        modeSummaries[key] = label(texts, summary, 14, Ui.MUTED).apply { setPadding(0, dp(2), 0, 0) }
        card.addView(texts, LinearLayout.LayoutParams(0, -2, 1f))
        val check = TextView(this).apply {
            tag = "check"
            text = "✓"
            gravity = Gravity.CENTER
            textSize = 15f
            typeface = Ui.MEDIUM
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        card.addView(check, LinearLayout.LayoutParams(dp(26), dp(26)).apply { leftMargin = dp(12) })
        card.setOnClickListener { toggleMode(key) }
        card.accessibilityDelegate = object : View.AccessibilityDelegate() {
            override fun onInitializeAccessibilityNodeInfo(host: View, info: AccessibilityNodeInfo) {
                super.onInitializeAccessibilityNodeInfo(host, info)
                info.className = RadioButton::class.java.name
                info.isCheckable = true
                info.isChecked = key == mode
            }
        }
        parent.addView(card, LinearLayout.LayoutParams(-1, -2).apply { setMargins(dp(12), dp(6), dp(12), dp(6)) })
        modeCards[key] = card
    }

    private fun paintModeCards() {
        for ((key, card) in modeCards) {
            val on = key == mode
            card.background = ripple(shape(if (on) Ui.soft() else Ui.SURFACE, 24, if (on) Ui.ACCENT else Ui.OUTLINE, if (on) 2 else 1), null)
            (card.findViewWithTag<TextView>("check")).apply {
                background = if (on) dot(Ui.ACCENT) else shape(0, 13, Ui.MUTED, 2)
                setTextColor(if (on) Ui.ON_ACCENT else 0)
            }
        }
    }

    // ---- screen ----

    override fun onCreate(saved: Bundle?) {
        super.onCreate(saved)
        prefs = getPreferences(MODE_PRIVATE)
        mode = prefs.getString("mode", null)
        sharing = prefs.getBoolean("sharing", false)
        writeMode()
        UsbService.clearPairing(this)
        Ui.load(this)

        val page = LinearLayout(this)
        page.orientation = LinearLayout.VERTICAL
        page.setBackgroundColor(Ui.BG)

        val header = LinearLayout(this)
        header.gravity = Gravity.CENTER_VERTICAL
        header.setPadding(dp(20), dp(14), dp(12), dp(10))
        header.addView(ImageView(this).apply { setImageResource(R.drawable.nexs_icon) }, dp(36), dp(36))
        val title = label(header, "NexS", 24, Ui.TEXT)
        title.typeface = android.graphics.Typeface.DEFAULT_BOLD
        title.setPadding(dp(12), 0, 0, 0)
        title.layoutParams = LinearLayout.LayoutParams(0, -2, 1f)
        val version = try { packageManager.getPackageInfo(packageName, 0).versionName } catch (ignored: PackageManager.NameNotFoundException) { "" }
        label(header, "v$version", 13, Ui.MUTED).setPadding(0, 0, dp(8), 0)
        val help = TextView(this).apply {
            text = "Ayuda"
            setTextColor(Ui.ACCENT)
            typeface = Ui.MEDIUM
            textSize = 14f
            gravity = Gravity.CENTER
            setPadding(dp(16), 0, dp(16), 0)
            background = ripple(shape(Ui.SURFACE_HIGH, 20), null)
            setOnClickListener { showHelp() }
        }
        header.addView(help, LinearLayout.LayoutParams(-2, dp(40)))
        page.addView(header)

        val scroll = ScrollView(this)
        val holder = LinearLayout(this)
        holder.orientation = LinearLayout.VERTICAL
        holder.setPadding(0, 0, 0, dp(16))
        scroll.addView(holder)
        page.addView(scroll, LinearLayout.LayoutParams(-1, 0, 1f))

        // Status card: the state in one line, what to do on the PC, and the live speed.
        val banner = LinearLayout(this)
        banner.orientation = LinearLayout.VERTICAL
        banner.background = shape(Ui.SURFACE, 28)
        banner.setPadding(dp(20), dp(18), dp(20), dp(18))
        val stateRow = LinearLayout(this)
        stateRow.gravity = Gravity.CENTER_VERTICAL
        statusDot = View(this)
        stateRow.addView(statusDot, LinearLayout.LayoutParams(dp(10), dp(10)).apply { rightMargin = dp(10) })
        bannerState = label(stateRow, "", 18, Ui.TEXT)
        bannerState.typeface = Ui.MEDIUM
        bannerState.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        bannerState.layoutParams = LinearLayout.LayoutParams(0, -2, 1f)
        bannerState.setOnClickListener { pc?.let { if (pending == null && !connected && mode != USB) { trust(it.fingerprint); connectTo(it) } } }
        banner.addView(stateRow)
        bannerText = label(banner, "", 15, Ui.MUTED)
        bannerText.setTextIsSelectable(true)
        bannerText.setLineSpacing(dp(2).toFloat(), 1f)
        bannerText.setPadding(0, dp(8), 0, 0)
        copyPassword = button(banner, "Copiar contraseña")
        copyPassword.setOnClickListener { copyWifiPassword() }
        session = SessionView(this)
        session.setPadding(0, dp(14), 0, 0)
        banner.addView(session)
        traffic = label(banner, "", 13, Ui.MUTED)
        traffic.setPadding(0, dp(6), 0, 0)
        holder.addView(banner, LinearLayout.LayoutParams(-1, -2).apply { setMargins(dp(12), dp(4), dp(12), dp(8)) })

        // Four tabs with a bottom bar, so each topic has its own place.
        val tabs = Array(4) { LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; holder.addView(this) } }

        // Conectar: the two ways a PC really connects, then the rest behind one link.
        var list = tabs[0]
        label(list, "Conectar la PC por", 14, Ui.ACCENT).apply {
            typeface = Ui.MEDIUM
            setPadding(dp(20), dp(12), dp(20), dp(4))
            if (Build.VERSION.SDK_INT >= 28) isAccessibilityHeading = true
        }
        modeCard(list, USB, "Cable USB", "Lo más rápido y estable. Además carga el móvil.", R.drawable.ic_fluent_usb_stick_24_regular)
        modeCard(list, DIRECT, "Wi-Fi Direct", "Sin cable ni router: una red solo para tu PC.", R.drawable.ic_fluent_phone_laptop_24_regular)
        val otherMode = mode == HOTSPOT || mode == WIFI
        val more = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; visibility = if (otherMode) View.VISIBLE else View.GONE }
        val moreToggle = TextView(this).apply {
            text = if (otherMode) "Ocultar otras formas" else "Otras formas de conectar"
            setTextColor(Ui.ACCENT)
            typeface = Ui.MEDIUM
            textSize = 14f
            gravity = Gravity.CENTER_VERTICAL
            minHeight = dp(48)
            setPadding(dp(20), 0, dp(20), 0)
            background = ripple(null, shape(0xffffffff.toInt(), 0))
        }
        moreToggle.setOnClickListener {
            val show = more.visibility != View.VISIBLE
            more.visibility = if (show) View.VISIBLE else View.GONE
            moreToggle.text = if (show) "Ocultar otras formas" else "Otras formas de conectar"
        }
        list.addView(moreToggle)
        list.addView(more)
        modeCard(more, HOTSPOT, "Wi-Fi del móvil", "Para otros móviles y tablets, con la protección de NexS.", R.drawable.ic_fluent_wifi_1_24_regular)
        modeCard(more, WIFI, "Mismo router Wi-Fi", "La PC y el móvil en el Wi-Fi de casa.", R.drawable.ic_fluent_router_24_regular)

        // Compartir: who uses the phone's Wi-Fi.
        list = tabs[1]
        section(list, "Quién usa la Wi-Fi del móvil")
        list.removeViewAt(list.childCount - 1) // this tab draws its own cards
        deviceList = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        list.addView(deviceList)

        // VPN
        list = section(tabs[2], "VPN (WireGuard)")
        vpnOn = row(list, "Usar VPN para lo que elijas", "", R.drawable.ic_wireguard) {
            if (Vpn.read(this) == null) { importVpn(); return@row }
            val on = !Vpn.prefs(this).getBoolean("on", false)
            Vpn.prefs(this).edit().putBoolean("on", on).apply()
            if (on) Vpn.start(applicationContext) else Vpn.stop()
            renderVpn()
        }
        vpnSummary = summaryOf(list)
        vpnServer = link(list, "Cambiar configuración", "", R.drawable.ic_fluent_arrow_sync_24_regular) { importVpn() }
        vpnSitesSummary = link(list, "Sitios que van por la VPN", "", R.drawable.ic_fluent_globe_shield_24_regular) { editVpnSites() }
        list = section(tabs[2], "Cuándo usarla")
        vpnShare = row(list, "Lo compartido por la Wi-Fi del móvil, por VPN", "Todo lo que usen otros dispositivos conectados a tu móvil sale por la VPN.", R.drawable.ic_fluent_share_android_24_regular) {
            val on = !Vpn.prefs(this).getBoolean("vpn_share_all", false)
            Vpn.prefs(this).edit().putBoolean("vpn_share_all", on).apply()
            Vpn.loadChoices(Vpn.prefs(this))
            renderVpn()
        }
        vpnFallback = row(list, "Si la VPN cae, seguir sin ella", "Apagado: lo elegido para la VPN se corta, así nadie ve tu ubicación real. Encendido: sigue por la conexión normal.", R.drawable.ic_fluent_arrow_sync_24_regular) {
            val on = !Vpn.prefs(this).getBoolean("vpn_fallback", false)
            Vpn.prefs(this).edit().putBoolean("vpn_fallback", on).apply()
            renderVpn()
        }
        link(list, "Guía de la VPN", "Cómo importar la configuración de Proton y qué va por la VPN.", R.drawable.ic_fluent_book_question_mark_24_regular) { showVpnGuide() }
        Vpn.init(this)
        renderVpn()

        // Más
        list = section(tabs[3], "Opciones")
        balance = row(list, "Sumar Wi-Fi y datos", "Usa las dos redes a la vez para ir más rápido. Gasta datos de tu tarifa.", R.drawable.ic_fluent_arrow_split_24_regular) {
            balance.isChecked = !balance.isChecked
            prefs.edit().putBoolean("balance", balance.isChecked).apply()
            UsbService.setBalance(applicationContext, balance.isChecked)
            render()
        }
        balance.isChecked = prefs.getBoolean("balance", true)
        background = row(list, "Funcionar con la pantalla apagada", "Evita que Android pause NexS para ahorrar batería.", R.drawable.ic_fluent_battery_charge_24_regular) {
            prefs.edit().remove("asked_battery").apply()
            askBatteryExemption()
        }
        link(list, "Conectar con código", "Solo si la PC no aparece sola.", R.drawable.ic_fluent_keyboard_24_regular) {
            manualPanel.visibility = if (manualPanel.visibility == View.VISIBLE) View.GONE else View.VISIBLE
            refreshAddresses()
        }
        manualPanel = LinearLayout(this)
        manualPanel.orientation = LinearLayout.VERTICAL
        manualPanel.setPadding(dp(20), dp(4), dp(20), dp(16))
        manualPanel.visibility = View.GONE
        list.addView(manualPanel)
        addresses = Spinner(this)
        addresses.minimumHeight = dp(48)
        manualPanel.addView(addresses)
        manualToggle = button(manualPanel, "", filled = true)
        manualToggle.setOnClickListener {
            if (UsbService.code != null) stopLink()
            else (addresses.selectedItem as LocalAddress?)?.let { startLink(it.ip) }
        }
        copyCode = button(manualPanel, "Copiar código para la PC")
        copyCode.setOnClickListener {
            val code = UsbService.code ?: return@setOnClickListener
            val clip = ClipData.newPlainText("NexS", code)
            if (Build.VERSION.SDK_INT >= 33) clip.description.extras = PersistableBundle().apply { putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true) }
            getSystemService(ClipboardManager::class.java).setPrimaryClip(clip)
        }
        list = section(tabs[3], "Acerca de NexS")
        link(list, "Cómo conectar", "Guía paso a paso de cada modo.", R.drawable.ic_fluent_book_question_mark_24_regular) { showHelp() }
        link(list, "Creado por fl2on", "github.com/fl2on", R.drawable.ic_github) { open("https://github.com/fl2on") }
        link(list, "Web del autor", "fl2on.dev", R.drawable.ic_fluent_globe_shield_24_regular) { open("https://fl2on.dev/") }

        page.addView(bottomBar(tabs, scroll))

        if (Build.VERSION.SDK_INT >= 35) {
            page.setOnApplyWindowInsetsListener { view, insets ->
                val bars = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                view.setPadding(bars.left, bars.top, bars.right, bars.bottom)
                insets
            }
        }
        setContentView(page)
        direct = DirectGroup(this) { ensureLink(); render() }
        // Reopened (an update, or Android closed it) in Wi-Fi Direct mode: bring the network and link back.
        if (mode == DIRECT && direct.available()) direct.toggle()
        handleIntent(intent)
    }

    /** Material 3 navigation bar: icon in a pill when selected, label always shown. */
    private fun bottomBar(tabs: Array<LinearLayout>, scroll: ScrollView): LinearLayout {
        val names = arrayOf("Conectar", "Compartir", "VPN", "Más")
        val icons = intArrayOf(R.drawable.ic_fluent_usb_stick_24_regular, R.drawable.ic_fluent_share_android_24_regular, R.drawable.ic_wireguard, R.drawable.ic_more)
        val bar = LinearLayout(this)
        bar.setBackgroundColor(Ui.SURFACE)
        bar.setPadding(0, dp(6), 0, dp(6))
        val items = arrayOfNulls<LinearLayout>(4)
        fun select() {
            val chosen = prefs.getInt("tab", 0)
            for (i in 0 until 4) {
                val on = i == chosen
                tabs[i].visibility = if (on) View.VISIBLE else View.GONE
                val item = items[i]!!
                item.isSelected = on // TalkBack says «seleccionado»
                (item.getChildAt(0) as ImageView).apply {
                    background = if (on) shape(Ui.PILL, 16) else null
                    imageTintList = ColorStateList.valueOf(if (on) Ui.ACCENT else Ui.MUTED)
                }
                (item.getChildAt(1) as TextView).apply {
                    setTextColor(if (on) Ui.TEXT else Ui.MUTED)
                    typeface = if (on) Ui.MEDIUM else android.graphics.Typeface.DEFAULT
                }
            }
        }
        for (i in 0 until 4) {
            val item = LinearLayout(this)
            item.orientation = LinearLayout.VERTICAL
            item.gravity = Gravity.CENTER
            item.minimumHeight = dp(64)
            item.background = RippleDrawable(ColorStateList.valueOf(0x22ffffff), null, null)
            item.addView(ImageView(this).apply {
                setImageResource(icons[i])
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
                setPadding(dp(20), dp(4), dp(20), dp(4))
            }, dp(64), dp(32))
            label(item, names[i], 12, Ui.MUTED).apply { gravity = Gravity.CENTER; setPadding(0, dp(4), 0, 0) }
            item.contentDescription = names[i]
            item.setOnClickListener {
                prefs.edit().putInt("tab", i).apply()
                select()
                scroll.scrollTo(0, 0)
            }
            bar.addView(item, LinearLayout.LayoutParams(0, -2, 1f))
            items[i] = item
        }
        select()
        return bar
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleIntent(intent)
    }

    /** The PC opens NexS over the cable with usb=true: switch to USB mode with no questions. */
    private fun handleIntent(intent: Intent?) {
        if (intent != null && intent.getBooleanExtra("usb", false)) {
            intent.removeExtra("usb")
            // Your choice here wins over the PC: with the cable turned off, or Wi-Fi Direct (or any other
            // way) chosen, a plugged-in cable only charges. Tap «Cable USB» to use it.
            if (!prefs.getBoolean("usb_paused", false) && (mode == null || mode == USB)) setMode(USB)
        }
    }

    // ---- modes ----

    private fun toggleMode(chosen: String) {
        prefs.edit().putBoolean("usb_paused", mode == USB && chosen == mode).apply()
        if (chosen == mode) {
            setMode(null)
            return
        }
        if (chosen == USB && Settings.Global.getInt(contentResolver, Settings.Global.ADB_ENABLED, 0) == 0) {
            AlertDialog.Builder(this)
                .setTitle("Activa la depuración USB")
                .setMessage("El modo cable usa la depuración USB. Solo hay que activarla una vez:\n\n" +
                    "1. Ajustes › Información del teléfono › toca 7 veces «Número de compilación».\n" +
                    "2. Ajustes › Opciones de desarrollador › activa «Depuración USB».\n" +
                    "3. Conecta el cable y abre NexS en la PC. Acepta el aviso «Permitir».")
                .setPositiveButton("Abrir ajustes") { _, _ ->
                    try { startActivity(Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS)) }
                    catch (missing: ActivityNotFoundException) { startActivity(Intent(Settings.ACTION_DEVICE_INFO_SETTINGS)) }
                }
                .setNegativeButton("Cancelar", null)
                .show()
            return
        }
        setMode(chosen)
    }

    private fun setMode(chosen: String?) {
        val previous = mode
        if (chosen != null && chosen == previous) { // already in this mode: just make sure it runs
            ensureLink()
            render()
            return
        }
        mode = chosen
        prefs.edit().putString("mode", chosen).apply()
        writeMode()
        if (previous == HOTSPOT && chosen != HOTSPOT && !sharing) stopHotspot() // sharing with others keeps it
        if (previous == DIRECT && chosen != DIRECT && direct.active()) direct.toggle()
        if (UsbService.code != null) stopLink()
        pending = null
        if (chosen == HOTSPOT) startHotspot()
        if (chosen == DIRECT && !direct.active()) direct.toggle()
        ensureLink()
        render()
    }

    /** Starts the link on the address that belongs to the chosen mode, once that network exists. */
    private fun ensureLink() {
        val mode = mode ?: return
        if (UsbService.code != null) return
        if (mode == USB) {
            startLink(UsbService.USB_ADDRESS)
            return
        }
        refreshAddresses()
        for (i in 0 until addresses.count) {
            val item = addresses.getItemAtPosition(i) as LocalAddress
            val fits = when (mode) {
                DIRECT -> item.name == "Wi-Fi Direct"
                HOTSPOT -> item.ip == hotspotIp
                else -> item.name == "Wi-Fi"
            }
            if (fits) {
                startLink(item.ip)
                return
            }
        }
    }

    private fun startHotspot() {
        if (hotspot != null) return
        val permission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.NEARBY_WIFI_DEVICES else Manifest.permission.ACCESS_FINE_LOCATION
        if (checkSelfPermission(permission) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(permission), 3)
            return
        }
        beforeHotspot = currentIps()
        try {
            applicationContext.getSystemService(WifiManager::class.java).startLocalOnlyHotspot(object : WifiManager.LocalOnlyHotspotCallback() {
                override fun onStarted(reservation: WifiManager.LocalOnlyHotspotReservation) {
                    hotspot = reservation
                    if (Build.VERSION.SDK_INT >= 30) {
                        val config = reservation.softApConfiguration
                        @Suppress("DEPRECATION")
                        hotspotName = config.ssid
                        hotspotPassword = config.passphrase
                    } else {
                        @Suppress("DEPRECATION")
                        val config = reservation.wifiConfiguration
                        @Suppress("DEPRECATION")
                        hotspotName = config?.SSID
                        @Suppress("DEPRECATION")
                        hotspotPassword = config?.preSharedKey
                    }
                    findHotspotIp(20)
                    render()
                }

                override fun onFailed(reason: Int) {
                    hotspot = null
                    hotspotName = null
                    if (reason == ERROR_INCOMPATIBLE_MODE) { // Android's own hotspot is on: share through it (your name and password)
                        val ap = hotspotGuess()
                        if (ap.isNotEmpty()) {
                            beforeHotspot = currentIps().apply { removeAll(ap.toSet()) }
                            findHotspotIp(0)
                            bannerState.text = "Compartiendo por el punto de acceso de Android."
                            return
                        }
                    }
                    bannerState.text = if (reason == ERROR_INCOMPATIBLE_MODE) "Desactiva el punto de acceso del sistema y vuelve a intentarlo."
                        else "Android no pudo crear la red. Activa el Wi-Fi y la ubicación."
                    if (mode == DIRECT && reason == ERROR_INCOMPATIBLE_MODE) // one radio can't host both networks
                        bannerState.text = "Con la PC por Wi-Fi Direct, este móvil no puede crear otra Wi-Fi. Conecta la PC por cable para compartir a la vez."
                    setSharing(false)
                    if (mode == HOTSPOT) setMode(null)
                }

                override fun onStopped() {
                    // Android closed it (Wi-Fi switched, another hotspot, the system needed the radio): start it again once.
                    stopHotspot()
                    if (mode == HOTSPOT || sharing) {
                        bannerState.text = "Android cerró la Wi-Fi del móvil. Creándola de nuevo…"
                        main.postDelayed({ if ((mode == HOTSPOT || sharing) && hotspot == null) startHotspot() }, 2000)
                    }
                    render()
                }
            }, main)
        } catch (error: IllegalStateException) {
            bannerState.text = "Android no permite crear la red ahora. Revisa Wi-Fi y ubicación."
        } catch (error: SecurityException) {
            bannerState.text = "Android no permite crear la red ahora. Revisa Wi-Fi y ubicación."
        }
    }

    private fun findHotspotIp(attempts: Int) {
        var fresh = currentIps().filter { it !in beforeHotspot }
        if (fresh.isEmpty() && attempts < 14) fresh = hotspotGuess() // ponytail: guess after 3 s; the address already existed (a hotspot left over before)
        val ip = fresh.firstOrNull()
        if (ip != null) {
            hotspotIp = ip
            if (shared == null) {
                shared = try { SharedProxy(applicationContext, ip) } catch (busy: IOException) { null }
            }
            ensureLink()
            render()
            return
        }
        if (attempts > 0) main.postDelayed({ findHotspotIp(attempts - 1) }, 500)
    }

    private var sharing = false

    private fun setSharing(on: Boolean) {
        sharing = on
        prefs.edit().putBoolean("sharing", on).apply()
    }

    private fun stopHotspot() {
        hotspot?.close()
        hotspot = null
        shared?.close()
        shared = null
        hotspotName = null
        hotspotPassword = null
        hotspotIp = null
    }

    /**
     * The shared Wi-Fi in big, readable text, with one tap to copy the password or send both by any app.
     * Android picks the name and password of NexS's Wi-Fi (apps can't choose them); to use your own,
     * turn on Android's hotspot with your name and password and NexS shares through it.
     */
    private fun wifiCard(parent: LinearLayout) {
        val card = LinearLayout(this)
        card.orientation = LinearLayout.VERTICAL
        card.setPadding(dp(20), dp(18), dp(20), dp(18))
        card.background = shape(Ui.SURFACE, 24)
        parent.addView(card, LinearLayout.LayoutParams(-1, -2).apply { setMargins(dp(12), dp(4), dp(12), dp(12)) })
        val system = hotspot == null
        val title = label(card, if (system) "Punto de acceso de Android" else "Tu Wi-Fi para compartir", 14, Ui.MUTED)
        if (Build.VERSION.SDK_INT >= 28) title.isAccessibilityHeading = true
        val name = if (system) "El de los ajustes de Android" else hotspotName
        label(card, name ?: "Creando…", 22, Ui.TEXT).apply { typeface = android.graphics.Typeface.DEFAULT_BOLD; setTextIsSelectable(true) }
        val password = hotspotPassword
        if (!system && password != null) {
            label(card, "Contraseña: $password", 18, Ui.TEXT).apply { setTextIsSelectable(true); setPadding(0, dp(4), 0, 0) }
            // QR the camera of any phone (Android 10+, iPhone) reads to join, no typing.
            wifiQr(hotspotName ?: "", password, dp(220))?.let { qr ->
                card.addView(ImageView(this).apply {
                    setImageBitmap(qr)
                    background = shape(0xffffffff.toInt(), 16)
                    setPadding(dp(12), dp(12), dp(12), dp(12))
                    contentDescription = "Código QR de la Wi-Fi $hotspotName. Escanéalo con la cámara del otro móvil para conectarte."
                }, LinearLayout.LayoutParams(dp(244), dp(244)).apply { gravity = Gravity.CENTER_HORIZONTAL; topMargin = dp(14) })
                label(card, "Escanéalo con la cámara del otro móvil", 13, Ui.MUTED).apply { gravity = Gravity.CENTER; setPadding(0, dp(6), 0, dp(4)) }
            }
            button(card, "Copiar contraseña", filled = true).setOnClickListener { copyWifiPassword() }
            button(card, "Enviar nombre y contraseña").setOnClickListener {
                startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("text/plain")
                    .putExtra(Intent.EXTRA_TEXT, "Wi-Fi: $hotspotName\nContraseña: $password"), "Enviar la Wi-Fi"))
            }
        }
        label(card, if (system) "Usa tu propio nombre y contraseña: NexS comparte a través del punto de acceso de Android."
            else "Android elige este nombre y contraseña y los cambia cada vez. Para usar los tuyos, activa el punto de acceso de Android con tu nombre y contraseña: NexS lo usará.",
            13, Ui.MUTED).setPadding(0, dp(10), 0, 0)
        button(card, if (system) "Cambiar nombre o contraseña" else "Usar mi nombre y contraseña").setOnClickListener {
            val tether = Intent().setClassName("com.android.settings", "com.android.settings.TetherSettings")
            try { startActivity(tether) }
            catch (missing: ActivityNotFoundException) { startActivity(Intent(Settings.ACTION_WIRELESS_SETTINGS)) }
            catch (missing: SecurityException) { startActivity(Intent(Settings.ACTION_WIRELESS_SETTINGS)) }
        }
    }

    /** The password of whichever network NexS is showing (Wi-Fi Direct or the phone's Wi-Fi). */
    private fun copyWifiPassword() {
        val password = (if (mode == DIRECT) direct.password else hotspotPassword) ?: return
        val clip = ClipData.newPlainText("Contraseña Wi-Fi", password)
        if (Build.VERSION.SDK_INT >= 33) clip.description.extras = PersistableBundle().apply { putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true) }
        getSystemService(ClipboardManager::class.java).setPrimaryClip(clip)
        if (Build.VERSION.SDK_INT < 33) Toast.makeText(this, "Contraseña copiada", Toast.LENGTH_SHORT).show() // 13+ shows its own
    }

    private fun renderDevices() {
        val proxy = shared
        deviceList.removeAllViews()
        // Sharing is its own switch: it never changes how the PC connects (cable, Wi-Fi Direct or Wi-Fi).
        val on = sharing || mode == HOTSPOT
        val state = when {
            !on -> "Crea una Wi-Fi para tus otros dispositivos, con la protección de NexS. Tu PC sigue conectada como esté."
            proxy == null -> "Creando la Wi-Fi… Toca para cancelar."
            mode == HOTSPOT -> "Activa. Tu PC también se conecta por esta Wi-Fi."
            else -> "Activa. Toca para dejar de compartir."
        }
        row(group(deviceList), "Compartir la Wi-Fi del móvil", state, R.drawable.ic_fluent_wifi_1_24_regular) {
            if (!on) { setSharing(true); startHotspot(); render(); return@row }
            if (mode != HOTSPOT) { setSharing(false); stopHotspot(); render(); return@row }
            AlertDialog.Builder(this) // the PC rides on this Wi-Fi: say so before cutting it
                .setTitle("¿Dejar de compartir?")
                .setMessage("Tu PC también está conectada por esta Wi-Fi y se desconectará. Para que siga conectada, usa el cable o Wi-Fi Direct.")
                .setPositiveButton("Dejar de compartir") { _, _ -> setSharing(false); setMode(null) }
                .setNegativeButton("Cancelar") { _, _ -> render() }
                .show()
        }.isChecked = on
        if (!on || proxy == null) {
            if (!on) label(deviceList, "Aquí verás quién se conecta, cuánto gasta cada uno, y podrás limitarlo o bloquearlo. " +
                "Bloquea anuncios, rastreadores y estafas a todos.", 14, Ui.MUTED).setPadding(dp(20), dp(4), dp(20), dp(12))
            return
        }
        wifiCard(deviceList)
        joinSteps(deviceList, proxy)
        if (proxy.devices.isEmpty()) {
            label(deviceList, "Nadie conectado todavía.", 14, Ui.MUTED).setPadding(dp(20), dp(12), dp(20), dp(12))
            return
        }
        val list = section(deviceList, "Conectados")
        for (device in proxy.devices.values) {
            val limit = if (device.blocked) "Bloqueado" else if (device.limitKbps > 0) "Límite ${device.limitKbps / 1000} Mb/s" else "Sin límite"
            val summary = String.format(Locale.getDefault(), "%.1f MB · %d amenazas bloqueadas · %s",
                device.bytes.get() / 1048576.0, device.blockedCount.get(), limit)
            row(list, device.name, summary, null) { manageDevice(device) }.isChecked = !device.blocked
        }
    }

    /**
     * What to do on the other device, in order. Android's own Wi-Fi for apps has no internet of its
     * own: devices reach it through NexS, which is what protects them. One address to paste.
     */
    private fun joinSteps(parent: LinearLayout, proxy: SharedProxy) {
        val pac = "http://${proxy.address()}:${SharedProxy.PORT}/proxy.pac"
        val card = LinearLayout(this)
        card.orientation = LinearLayout.VERTICAL
        card.setPadding(dp(20), dp(18), dp(20), dp(18))
        card.background = shape(Ui.SURFACE, 24)
        parent.addView(card, LinearLayout.LayoutParams(-1, -2).apply { setMargins(dp(12), dp(4), dp(12), dp(12)) })
        label(card, "En el otro dispositivo", 14, Ui.MUTED)
        label(card, "1. Conéctate a esta Wi-Fi (escanea el código QR de arriba).\n" +
            "2. Mantén pulsada la red › Modificar › Proxy › Automático (en iPhone: Configurar proxy › Automático).\n" +
            "3. Pega esta dirección:", 15, Ui.TEXT).setPadding(0, dp(8), 0, dp(6))
        label(card, pac, 16, Ui.ACCENT).apply { typeface = android.graphics.Typeface.MONOSPACE; setTextIsSelectable(true) }
        button(card, "Copiar dirección", filled = true).setOnClickListener {
            getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Proxy NexS", pac))
            if (Build.VERSION.SDK_INT < 33) Toast.makeText(this, "Dirección copiada", Toast.LENGTH_SHORT).show()
        }
        button(card, "Enviar los pasos").setOnClickListener {
            startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_TEXT,
                "Wi-Fi: $hotspotName\nContraseña: $hotspotPassword\nProxy automático: $pac"), "Enviar los pasos"))
        }
        label(card, "¿Prefieres no configurar nada? Activa el punto de acceso normal de Android: funciona sin pasos, pero sin la protección de NexS.",
            13, Ui.MUTED).setPadding(0, dp(10), 0, 0)
    }

    private fun manageDevice(device: SharedProxy.Device) {
        val options = arrayOf(if (device.blocked) "Permitir internet" else "Bloquear internet", "Sin límite", "Límite 1 Mb/s", "Límite 5 Mb/s", "Límite 10 Mb/s")
        AlertDialog.Builder(this)
            .setTitle("${device.name} · ${device.ip}")
            .setItems(options) { _, which ->
                if (which == 0) device.blocked = !device.blocked
                else device.limitKbps = intArrayOf(0, 0, 1000, 5000, 10000)[which]
                renderDevices()
            }
            .show()
    }

    // ---- link ----

    private fun startLink(address: String) {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED &&
            !prefs.getBoolean("asked_notifications", false)) {
            prefs.edit().putBoolean("asked_notifications", true).apply()
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        }
        askBatteryExemption()
        startForegroundService(Intent(this, UsbService::class.java).putExtra("address", address).putExtra("balance", balance.isChecked))
    }

    private fun stopLink() {
        pending = null
        if (!stopService(Intent(this, UsbService::class.java))) render()
    }

    // Your PCs: ones you tapped, and the one on the cable, which writes its key in this app's folder
    // (only the PC over ADB can write there; an intent extra could come from any app).
    /** The chosen way, where the PC reads it over the cable: so it knows the cable only charges. */
    private fun writeMode() {
        try { getExternalFilesDir(null)?.let { java.io.File(it, "mode.txt").writeText(mode ?: "") } } catch (ignored: java.io.IOException) { }
    }

    private fun trusted(target: NearbyPc) = target.fingerprint in prefs.getStringSet("pcs", emptySet())!! ||
        try { getExternalFilesDir(null)?.let { java.io.File(it, "pc.txt").readText().trim() } == target.fingerprint } catch (e: java.io.IOException) { false }

    private fun trust(fingerprint: String) {
        prefs.edit().putStringSet("pcs", prefs.getStringSet("pcs", emptySet())!! + fingerprint).apply()
    }

    private fun connectTo(target: NearbyPc) {
        refreshAddresses()
        pending = target
        for (i in 0 until addresses.count) {
            val local = addresses.getItemAtPosition(i) as LocalAddress
            if (local.matches(target.peer.address)) {
                if (UsbService.code?.startsWith(local.ip + ":") == true) sendPending() else startLink(local.ip)
                render()
                return
            }
        }
        pending = null
        bannerState.text = "Tu PC está en otra red."
    }

    private fun askBatteryExemption() {
        val power = getSystemService(PowerManager::class.java)
        if (power.isIgnoringBatteryOptimizations(packageName) || prefs.getBoolean("asked_battery", false)) return
        prefs.edit().putBoolean("asked_battery", true).apply()
        try {
            @Suppress("BatteryLife")
            startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, Uri.parse("package:$packageName")))
        } catch (ignored: ActivityNotFoundException) {
            // Some ROMs hide this screen; the wake locks still apply.
        }
    }

    // ---- VPN ----

    private fun renderVpn() {
        if (!::vpnOn.isInitialized) return
        val vpn = Vpn.prefs(this)
        val on = vpn.getBoolean("on", false)
        vpnOn.isChecked = on
        val server = Vpn.serverName(this)
        vpnSummary.text = if (server == null) "Toca para importar tu configuración de Proton u otra VPN WireGuard."
            else if (on) Vpn.state() + " · solo va por la VPN lo que elijas" else "Apagada. Toca para activarla."
        vpnServer.text = if (server == null) "Ninguna todavía." else "Servidor: $server. Cuando caduque, importa la nueva y reemplaza a esta."
        val sites = (vpn.getString("vpn_sites", "") ?: "").trim()
        vpnSitesSummary.text = if (sites.isEmpty()) "Ninguno. En la PC también puedes elegir apps o sitios." else sites.replace(Regex("\\s+"), ", ")
        vpnShare.isChecked = vpn.getBoolean("vpn_share_all", false)
        vpnFallback.isChecked = vpn.getBoolean("vpn_fallback", false)
    }

    private fun importVpn() {
        AlertDialog.Builder(this)
            .setTitle("Configuración de WireGuard")
            .setMessage("En account.protonvpn.com › Descargas › WireGuard, crea una configuración y descarga el archivo .conf, o copia su texto.")
            .setPositiveButton("Elegir archivo") { _, _ ->
                val pick = Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*")
                @Suppress("DEPRECATION")
                try { startActivityForResult(pick, PICK_WIREGUARD) } catch (missing: ActivityNotFoundException) { toastVpn("No hay un explorador de archivos.") }
            }
            .setNeutralButton("Pegar texto copiado") { _, _ ->
                val clip = getSystemService(ClipboardManager::class.java)?.primaryClip
                val text = if (clip != null && clip.itemCount > 0) clip.getItemAt(0).coerceToText(this) else null
                useVpnConfig(text?.toString())
            }
            .setNegativeButton("Cancelar", null)
            .show()
    }

    @Deprecated("Activity result API needs androidx; this app has no dependencies")
    override fun onActivityResult(request: Int, result: Int, data: Intent?) {
        @Suppress("DEPRECATION")
        super.onActivityResult(request, result, data)
        val uri = data?.data
        if (request != PICK_WIREGUARD || result != RESULT_OK || uri == null) return
        try {
            contentResolver.openInputStream(uri).use { input ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(4096)
                while (input != null && out.size() < 16384) {
                    val n = input.read(buffer)
                    if (n <= 0) break
                    out.write(buffer, 0, n)
                }
                useVpnConfig(out.toString("UTF-8"))
            }
        } catch (error: IOException) {
            toastVpn("No se pudo leer el archivo.")
        }
    }

    private fun useVpnConfig(text: String?) {
        val problem = Vpn.save(this, text)
        if (problem != null) { toastVpn(problem); return }
        Vpn.stop()
        Vpn.prefs(this).edit().putBoolean("on", true).apply()
        Vpn.start(applicationContext)
        toastVpn("Configuración guardada solo en este móvil. VPN activada.")
        renderVpn()
    }

    private fun editVpnSites() {
        val input = EditText(this)
        input.setText(Vpn.prefs(this).getString("vpn_sites", ""))
        input.hint = "ejemplo.com\nspeedtest.net"
        input.minLines = 4
        input.setPadding(dp(20), dp(12), dp(20), dp(12))
        AlertDialog.Builder(this)
            .setTitle("Sitios que van por la VPN")
            .setMessage("Uno por línea. Cada sitio incluye sus subdominios. Vale para este móvil y lo que compartes; para la PC, elígelo también en NexS de la PC.")
            .setView(input)
            .setPositiveButton("Guardar") { _, _ ->
                Vpn.prefs(this).edit().putString("vpn_sites", input.text.toString().trim()).apply()
                Vpn.loadChoices(Vpn.prefs(this))
                renderVpn()
            }
            .setNegativeButton("Cancelar", null)
            .show()
    }

    private fun showVpnGuide() {
        AlertDialog.Builder(this)
            .setTitle("Guía de la VPN")
            .setMessage("1. En account.protonvpn.com › Descargas › Configuración de WireGuard, crea una configuración (por ejemplo, «NexS»), elige un servidor y pulsa Descargar.\n" +
                "2. Aquí, en «Cambiar configuración», elige ese archivo o pega su texto.\n" +
                "3. Activa «Usar VPN para lo que elijas».\n\n" +
                "Qué va por la VPN (el resto sigue directo, con el ping más bajo):\n" +
                "   • Apps de la PC: en NexS de la PC, Datos y juegos › «Red: VPN».\n" +
                "   • Sitios: en «Sitios que van por la VPN», aquí o en la PC.\n" +
                "   • Lo compartido por la Wi-Fi del móvil: con su interruptor.\n\n" +
                "Si se cae una red: si Wi-Fi o datos pierden internet, NexS lo detecta (Android deja de validarla) y todo pasa a la otra al instante. " +
                "Si cae la VPN, NexS la reinicia sola; mientras tanto lo elegido para ella se corta (así nadie ve tu ubicación real), salvo que actives «Si la VPN cae, seguir sin ella».\n" +
                "La configuración caduca: cuando Proton te dé una nueva, impórtala y reemplaza a la anterior.\n" +
                "En la PC, las apps con Red VPN también envían UDP por WireGuard. Si la VPN falla, ese UDP se bloquea.")
            .setPositiveButton("Entendido", null)
            .show()
    }

    private fun toastVpn(text: String) = Toast.makeText(this, text, Toast.LENGTH_LONG).show()

    private fun open(url: String) {
        try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url))) } catch (ignored: ActivityNotFoundException) { }
    }

    private fun showHelp() {
        AlertDialog.Builder(this)
            .setTitle("Cómo conectar")
            .setNeutralButton("fl2on.dev") { _, _ -> open("https://fl2on.dev/") }
            .setMessage("1. Abre NexS en tu PC con Windows.\n" +
                "2. Elige cómo conectar aquí:\n" +
                "   • Cable USB: conecta el cable y listo. La PC abre NexS en el móvil y se conecta sola.\n" +
                "   • Wi-Fi Direct: conecta la PC a la red que aparece arriba. La próxima vez se reconecta sola.\n" +
                "   • En «Otras formas»: la Wi-Fi del móvil para otros dispositivos, o el mismo router de casa.\n" +
                "3. La primera vez, comprueba que la clave coincide en ambas pantallas.\n\n" +
                "Puedes apagar la pantalla: la conexión sigue.\n\n" +
                "NexS, creado por fl2on · github.com/fl2on · fl2on.dev")
            .setPositiveButton("Entendido", null)
            .show()
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, results: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, results)
        val granted = results.isNotEmpty() && results[0] == PackageManager.PERMISSION_GRANTED
        if (requestCode == 2 && granted) direct.toggle()
        if (requestCode == 3 && granted) startHotspot()
        if ((requestCode == 2 || requestCode == 3) && !granted) setMode(null)
    }

    override fun onStart() {
        super.onStart()
        UsbService.stateChanged = update
        refreshAddresses()
        if ((mode == HOTSPOT || sharing) && hotspot == null) startHotspot()
        tick.run()
        render() // the screen's first state; later only events redraw it
        startDiscovery()
    }

    private fun startDiscovery() {
        try {
            val socket = DatagramSocket(null)
            socket.reuseAddress = true // the previous screen may still be closing its socket
            socket.bind(InetSocketAddress(43871))
            discovery = socket
            thread(name = "NexS discovery") {
                NearbyPc.listen(socket) { found ->
                    runOnUiThread {
                        if (discovery !== socket || pending != null) return@runOnUiThread
                        val current = pc
                        if (current != null && current.title != found.title && SystemClock.elapsedRealtime() - current.seen < 6500) return@runOnUiThread
                        pc = found
                        main.removeCallbacks(expire)
                        main.postDelayed(expire, 6500)
                        // On NexS's own networks the PC on them is the user's: connect without a tap.
                        // Only a PC you already chose (tapped once, or that told its key over the cable):
                        // anyone else on the network could announce itself to receive the link.
                        if (!connected && (mode == HOTSPOT || mode == DIRECT) && trusted(found)) connectTo(found)
                        render()
                    }
                }
            }
        } catch (error: SocketException) {
            main.postDelayed({ if (discovery == null && UsbService.stateChanged === update) startDiscovery() }, 2000)
        }
    }

    override fun onStop() {
        discovery?.close()
        discovery = null
        pc = null
        main.removeCallbacks(expire)
        main.removeCallbacks(tick)
        if (UsbService.stateChanged === update) UsbService.stateChanged = null
        super.onStop()
    }

    // ---- state ----

    private fun render() {
        val code = UsbService.code
        if (code != null && pending != null) sendPending()
        paintModeCards()

        val transport = when (mode) { USB -> "USB"; HOTSPOT -> "punto de acceso"; DIRECT -> "Wi-Fi Direct"; else -> "Wi-Fi" }
        val sharedNow = shared
        var password: String? = null
        bannerText.text = when (mode) {
            null -> "Abre NexS en tu PC y elige abajo cómo conectar.\nCon el cable USB no hace falta nada más."
            USB -> "Conecta el cable USB y abre NexS en la PC. La PC se conecta sola."
            HOTSPOT -> when {
                hotspotName == null && sharedNow != null -> "Compartiendo por el punto de acceso de Android (con tu nombre y contraseña).\n" +
                    "Para otros dispositivos, mira los pasos en Compartir."
                hotspotName == null -> "Creando la red Wi-Fi…"
                else -> {
                    password = hotspotPassword
                    "Conecta tu PC u otros dispositivos al Wi-Fi:\nNombre: $hotspotName\nContraseña: $hotspotPassword" +
                        (if (sharedNow == null) "" else "\nPara otros dispositivos, mira los pasos en Compartir.")
                }
            }
            DIRECT -> if (direct.name == null) direct.message ?: "Creando la red Wi-Fi Direct…"
                else {
                    password = direct.password
                    "Conecta el Wi-Fi de la PC a esta red:\nNombre: ${direct.name}\nContraseña: ${direct.password}" +
                        (direct.message?.let { "\n$it" } ?: "")
                }
            else -> "Conecta la PC y el móvil al mismo Wi-Fi y abre NexS en la PC."
        }
        copyPassword.visibility = if (password != null && !connected) View.VISIBLE else View.GONE

        val found = pc
        val color: Int
        if (code != null && connected) {
            bannerState.text = "Conectado a tu PC · $transport"
            color = Ui.ACCENT
        } else if (found != null && mode != USB) {
            bannerState.text = if (pending != null) "Conectando con ${found.title}…" else "PC encontrada: ${found.title} · toca para conectar"
            color = Ui.ACCENT
        } else if (code != null) {
            val pin = code.split("/")[1].substring(0, 10).uppercase(Locale.ROOT)
            bannerState.text = "Esperando a la PC · clave $pin"
            color = Ui.WARN
        } else if (UsbService.error != null) {
            bannerState.text = UsbService.error
            color = Ui.WARN
            pending = null
        } else {
            bannerState.text = if (mode == null) "Sin conectar" else "Preparando $transport…"
            color = Ui.MUTED
        }
        bannerState.setTextColor(if (color == Ui.MUTED) Ui.TEXT else color)
        statusDot.background = dot(color)

        modeSummaries[DIRECT]?.text = when {
            !direct.available() -> "No disponible en este móvil."
            direct.message != null && mode == DIRECT && direct.name == null -> direct.message
            else -> "Sin cable ni router: una red solo para tu PC."
        }
        background.isChecked = getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(packageName)
        manualToggle.text = if (code == null) "Esperar a la PC en esta red" else "Desconectar"
        copyCode.visibility = if (code == null) View.GONE else View.VISIBLE
        addresses.isEnabled = code == null
    }

    private fun sendPending() {
        val selected = pending ?: return
        val code = UsbService.code ?: return
        pending = null
        thread(name = "NexS pairing") {
            try {
                selected.send(code)
            } catch (error: IOException) {
                runOnUiThread { bannerState.text = "No se pudo avisar a la PC. Prueba la conexión manual." }
            } catch (error: GeneralSecurityException) {
                runOnUiThread { bannerState.text = "No se pudo avisar a la PC. Prueba la conexión manual." }
            }
        }
    }

    private class LocalAddress(val name: String, val ip: String, val prefix: Int) {
        fun matches(peer: InetAddress): Boolean = try {
            val own = InetAddress.getByName(ip).address
            val other = peer.address
            other.size == 4 && prefix in 1..32 &&
                (0 until prefix).all { bit -> ((own[bit / 8].toInt() xor other[bit / 8].toInt()) and (128 shr (bit % 8))) == 0 }
        } catch (error: UnknownHostException) {
            false
        }

        override fun toString() = "$name · $ip"
    }

    /** A Wi-Fi address that is not the phone's own Wi-Fi connection, gateway-like (….1) first. */
    private fun hotspotGuess(): List<String> {
        @Suppress("DEPRECATION")
        val raw = applicationContext.getSystemService(WifiManager::class.java).connectionInfo.ipAddress
        val client = if (raw == 0) "" else "${raw and 255}.${raw shr 8 and 255}.${raw shr 16 and 255}.${raw ushr 24}"
        val guess = mutableListOf<String>()
        for (item in scan()) {
            if (item.name != "Wi-Fi" || item.ip == client) continue
            if (item.ip.endsWith(".1")) guess.add(0, item.ip) else guess.add(item.ip)
        }
        return guess
    }

    private fun currentIps(): MutableSet<String> = scan().mapTo(HashSet()) { it.ip }

    private fun scan(): List<LocalAddress> {
        val choices = mutableListOf<LocalAddress>()
        try {
            for (nic in NetworkInterface.getNetworkInterfaces()) {
                if (!nic.isUp || nic.isLoopback) continue
                val name = nic.name
                if (name.startsWith("rmnet") || name.startsWith("ccmni") || name.startsWith("tun") || name.startsWith("pdp") || name.startsWith("v4-")) continue
                val label = when {
                    name.startsWith("p2p") -> "Wi-Fi Direct"
                    name.startsWith("wlan") || name.startsWith("swlan") || name.startsWith("ap") -> "Wi-Fi"
                    name.startsWith("rndis") || name.startsWith("usb") || name.startsWith("ncm") -> "USB"
                    else -> name
                }
                for (item in nic.interfaceAddresses) {
                    val address = item.address
                    if (address is Inet4Address && address.isSiteLocalAddress)
                        choices.add(LocalAddress(label, address.hostAddress ?: continue, item.networkPrefixLength.toInt()))
                }
            }
        } catch (ignored: SocketException) {
            // A refresh can be retried after the network comes up.
        }
        return choices
    }

    private fun refreshAddresses() {
        val choices = scan()
        var changed = choices.size != addresses.count
        var i = 0
        while (!changed && i < choices.size) {
            changed = choices[i].ip != (addresses.getItemAtPosition(i) as LocalAddress).ip
            i++
        }
        if (changed) addresses.adapter = ArrayAdapter(this, android.R.layout.simple_spinner_dropdown_item, choices)
    }

    private companion object {
        const val USB = "usb"
        const val HOTSPOT = "hotspot"
        const val DIRECT = "direct"
        const val WIFI = "wifi"
        const val PICK_WIREGUARD = 77

        // These live as long as the process, not the screen: rotating or reopening keeps the hotspot.
        var hotspot: WifiManager.LocalOnlyHotspotReservation? = null
        var hotspotName: String? = null
        var hotspotPassword: String? = null
        var shared: SharedProxy? = null // other devices on the hotspot share the phone's internet through it
        var hotspotIp: String? = null

        /** «WIFI:T:WPA;S:name;P:password;;», the format phone cameras join from. Null if it can't be drawn. */
        fun wifiQr(ssid: String, password: String, size: Int): Bitmap? {
            val text = "WIFI:T:WPA;S:${qrEscape(ssid)};P:${qrEscape(password)};;"
            return try {
                val hints = EnumMap<EncodeHintType, Any>(EncodeHintType::class.java)
                hints[EncodeHintType.CHARACTER_SET] = "UTF-8"
                hints[EncodeHintType.MARGIN] = 0
                val matrix = QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, size, size, hints)
                val pixels = IntArray(size * size) { if (matrix.get(it % size, it / size)) 0xff000000.toInt() else 0xffffffff.toInt() }
                Bitmap.createBitmap(pixels, size, size, Bitmap.Config.ARGB_8888)
            } catch (error: WriterException) {
                null
            } catch (error: IllegalArgumentException) {
                null
            }
        }

        fun qrEscape(value: String) = value.replace("\\", "\\\\").replace(";", "\\;").replace(",", "\\,").replace(":", "\\:").replace("\"", "\\\"")
    }
}
