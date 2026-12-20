/*
 * Panel widget for fanctl.
 * Talks to the daemon through the fanctl CLI (socket /run/fanctl.sock, group wheel,
 * so no sudo needed). Polls every 5 s, every 1.5 s while the popup is open.
 * Click: popup with profiles, automation rules and sensors · middle click: 30 s boost.
 */
import QtQuick
import QtQuick.Layouts
import QtQuick.Controls as QQC2
import org.kde.plasma.plasmoid
import org.kde.plasma.core as PlasmaCore
import org.kde.plasma.components as PC3
import org.kde.plasma.extras as PlasmaExtras
import org.kde.plasma.plasma5support as P5Support
import org.kde.kirigami as Kirigami

PlasmoidItem {
    id: root

    readonly property string fanctl: "/usr/local/bin/fanctl"
    // Collapsed, "brief" is enough (no fan speeds; reading them costs hardware access)
    readonly property string jsonCmd: fanctl + (expanded ? " json" : " json brief")

    property var st: null          // last state from the daemon
    property string err: ""
    property string busy: ""       // profile id currently being switched to
    property string cmdErr: ""     // error of the last command (e.g. invalid rule)
    property bool rulesOpen: false
    property bool adding: false
    property int addKind: 0

    // Lists only change when their content changes – otherwise every refresh would
    // rebuild the delegates and could swallow a click.
    property var profileList: []
    property var ruleList: []
    property string _pkey: ""
    property string _rkey: ""
    function stabilize() {
        const pk = JSON.stringify(st.profiles);
        if (pk !== _pkey) { _pkey = pk; profileList = st.profiles; }
        const rk = JSON.stringify(st.rules);
        if (rk !== _rkey) { _rkey = rk; ruleList = st.rules; }
    }

    readonly property var profile: {
        if (!st) return null;
        for (const p of st.profiles) if (p.id === st.profile) return p;
        return null;
    }
    readonly property var cpu: sensor("cpu")
    readonly property var gpu: sensor("gpu")
    readonly property bool hot: st !== null && st.mode === "critical"
    readonly property bool loud: st !== null && (st.mode === "boost" || st.profile === "max")

    function sensor(n) {
        if (!st) return null;
        for (const s of st.sensors) if (s.name === n) return s;
        return null;
    }
    function nice(n) {
        return ({ cpu: "CPU", gpu: "Graphics card", nvme: "SSD", vrm: "CPU power (VRM)",
                  pch: "Chipset", board: "Mainboard", sys1: "Case",
                  sys2: "Case 2" })[n] || n;
    }
    function fanName(n) {
        return ({ cpu: "CPU fan", gpu: "GPU fan", sys1: "Case fan",
                  sys2: "Case fan 2" })[n] || n;
    }
    function profLabel(id) {
        for (const p of profileList) if (p.id === id) return p.label;
        return id;
    }
    function daysNice(d) {
        if (d === "") return "every day";
        if (d === "mon-fri") return "Mon–Fri";
        if (d === "sat-sun") return "Sat–Sun";
        return d.split(",").map(x => x.charAt(0).toUpperCase() + x.slice(1)).join(", ");
    }
    function ruleText(r) {
        if (r.kind === "time") return r.from + "–" + r.to + " · " + daysNice(r.days);
        return r.pattern === "@steam" ? "Any Steam game" : r.pattern + " running";
    }
    function autoText() {
        if (!st) return "";
        if (!st.automation) return "Off – the profile you pick stays active";
        if (st.auto_rule >= 0) return "Rule " + (st.auto_rule + 1) + ": " + st.auto_reason + " → " + profLabel(st.profile);
        return "No rule matches → " + profLabel(st.manual_profile);
    }
    function deg(s) { return s && s.temp !== null ? Math.round(s.temp) + " °C" : "–"; }
    function modeText() {
        if (!st) return "";
        switch (st.mode) {
        case "critical": return "CRITICAL – all fans 100 %";
        case "boost": return st.boost_left < 0 ? "Boost active" : "Boost · " + st.boost_left + " s left";
        case "manual": return "Manual";
        default: return "";
        }
    }

    function refresh() { exec.connectSource(jsonCmd); }
    onExpandedChanged: if (expanded) refresh()
    function shq(a) { return "'" + String(a).replace(/'/g, "'\\''") + "'"; }
    function run(args) {
        // shell-quoted; unique source so identical commands run again
        exec.connectSource(fanctl + " " + args.map(shq).join(" ") + " #" + Date.now());
    }

    P5Support.DataSource {
        id: exec
        engine: "executable"
        connectedSources: []
        onNewData: (source, data) => {
            disconnectSource(source);
            const ok = data["exit code"] === 0;
            if (source.indexOf(" json") > 0 && source.indexOf("#") < 0) {
                if (ok) {
                    try { root.st = JSON.parse(data.stdout); root.err = ""; root.stabilize(); }
                    catch (e) { root.err = "Invalid response from the daemon"; }
                } else {
                    root.st = null;
                    root.err = "The fanctl daemon is not running or not reachable.";
                }
            } else {
                root.cmdErr = ok ? "" : ((data.stderr || "").replace(/^fanctl: /, "").trim() || "Command failed");
                root.busy = "";
                root.refresh();
            }
        }
    }

    Timer {
        interval: 8000
        running: root.cmdErr !== ""
        onTriggered: root.cmdErr = ""
    }

    Timer {
        interval: root.expanded ? 1500 : 5000
        running: true
        repeat: true
        triggeredOnStart: true
        onTriggered: root.refresh()
    }

    Plasmoid.icon: Qt.resolvedUrl("../icons/fan.svg").toString()
    Plasmoid.status: hot ? PlasmaCore.Types.NeedsAttentionStatus : PlasmaCore.Types.ActiveStatus
    toolTipMainText: profile ? "Fans: " + profile.label : "Fan Control"
    toolTipSubText: st ? "CPU " + deg(cpu) + " · GPU " + deg(gpu)
                         + (modeText() ? " · " + modeText() : "")
                         + (st.auto_rule >= 0 ? "\nAutomation: " + st.auto_reason : "")
                         + "\nMiddle click: 30 s boost"
                       : err

    // ───────────── In the panel ─────────────
    compactRepresentation: MouseArea {
        id: compact
        readonly property bool vertical: Plasmoid.formFactor === PlasmaCore.Types.Vertical
        Layout.minimumWidth: vertical ? 0 : row.implicitWidth
        Layout.preferredWidth: Layout.minimumWidth
        hoverEnabled: true
        acceptedButtons: Qt.LeftButton | Qt.MiddleButton
        onClicked: mouse => {
            if (mouse.button === Qt.MiddleButton) root.run(["boost", "30"]);
            else root.expanded = !root.expanded;
        }

        RowLayout {
            id: row
            anchors.fill: parent
            spacing: Kirigami.Units.smallSpacing

            Kirigami.Icon {
                Layout.fillHeight: true
                Layout.preferredWidth: height
                source: Qt.resolvedUrl("../icons/fan.svg")
                isMask: true
                color: root.hot ? Kirigami.Theme.negativeTextColor
                     : root.loud ? Kirigami.Theme.neutralTextColor
                     : !root.st ? Kirigami.Theme.disabledTextColor
                     : Kirigami.Theme.textColor
                active: compact.containsMouse
            }
            PC3.Label {
                visible: !compact.vertical
                text: root.cpu ? Math.round(root.cpu.temp) + "°" : ""
                color: root.hot ? Kirigami.Theme.negativeTextColor : Kirigami.Theme.textColor
                Layout.rightMargin: Kirigami.Units.smallSpacing
            }
        }
    }

    // ───────────── Popup ─────────────
    fullRepresentation: PlasmaExtras.Representation {
        Layout.minimumWidth: Kirigami.Units.gridUnit * 22
        Layout.maximumWidth: Kirigami.Units.gridUnit * 26
        Layout.preferredWidth: Kirigami.Units.gridUnit * 24
        Layout.minimumHeight: body.implicitHeight + header.implicitHeight + Kirigami.Units.largeSpacing * 3
        Layout.preferredHeight: Layout.minimumHeight

        header: PlasmaExtras.PlasmoidHeading {
            RowLayout {
                anchors.fill: parent
                Kirigami.Heading {
                    level: 3
                    text: "Fans"
                    Layout.fillWidth: true
                }
                PC3.Label {
                    text: root.modeText()
                    color: root.hot ? Kirigami.Theme.negativeTextColor
                         : root.st && root.st.mode !== "auto" ? Kirigami.Theme.neutralTextColor
                         : Kirigami.Theme.disabledTextColor
                }
            }
        }

        ColumnLayout {
            id: body
            anchors.fill: parent
            anchors.margins: Kirigami.Units.largeSpacing
            spacing: Kirigami.Units.smallSpacing

            PlasmaExtras.PlaceholderMessage {
                visible: root.st === null
                Layout.fillWidth: true
                Layout.margins: Kirigami.Units.largeSpacing
                iconName: "dialog-warning"
                text: "No connection to fanctl"
                explanation: root.err + "\n\nsudo systemctl start fanctl"
            }

            // ── Automation ──
            RowLayout {
                visible: root.st !== null
                Layout.fillWidth: true
                Layout.leftMargin: Kirigami.Units.smallSpacing
                Layout.bottomMargin: Kirigami.Units.smallSpacing
                spacing: Kirigami.Units.largeSpacing
                Kirigami.Icon {
                    source: "chronometer"
                    Layout.preferredWidth: Kirigami.Units.iconSizes.medium
                    Layout.preferredHeight: Kirigami.Units.iconSizes.medium
                }
                ColumnLayout {
                    spacing: 0
                    Layout.fillWidth: true
                    PC3.Label {
                        text: "Automation"
                        font.bold: true
                        Layout.fillWidth: true
                    }
                    PC3.Label {
                        text: root.autoText()
                        font: Kirigami.Theme.smallFont
                        opacity: 0.7
                        wrapMode: Text.WordWrap
                        Layout.fillWidth: true
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 10
                    }
                }
                PC3.Switch {
                    id: autoSwitch
                    checked: root.st !== null && root.st.automation
                    onToggled: {
                        root.run(["automation", checked ? "on" : "off"]);
                        checked = Qt.binding(() => root.st !== null && root.st.automation);
                    }
                }
            }

            // ── Profiles ──
            Repeater {
                model: root.profileList
                delegate: PC3.ItemDelegate {
                    id: del
                    required property var modelData
                    readonly property bool current: root.st && modelData.id === root.st.profile
                    Layout.fillWidth: true
                    highlighted: current
                    onClicked: {
                        if (current) return;
                        root.busy = modelData.id;
                        root.run(["profile", modelData.id]);
                    }
                    contentItem: RowLayout {
                        spacing: Kirigami.Units.largeSpacing
                        Kirigami.Icon {
                            source: del.modelData.icon
                            Layout.preferredWidth: Kirigami.Units.iconSizes.medium
                            Layout.preferredHeight: Kirigami.Units.iconSizes.medium
                        }
                        ColumnLayout {
                            spacing: 0
                            Layout.fillWidth: true
                            PC3.Label {
                                text: del.modelData.label
                                font.bold: del.current
                                elide: Text.ElideRight
                                Layout.fillWidth: true
                                Layout.preferredWidth: Kirigami.Units.gridUnit * 10
                            }
                            PC3.Label {
                                text: del.modelData.desc
                                visible: text !== ""
                                font: Kirigami.Theme.smallFont
                                opacity: 0.7
                                wrapMode: Text.WordWrap
                                Layout.fillWidth: true
                                Layout.preferredWidth: Kirigami.Units.gridUnit * 10
                            }
                        }
                        PC3.BusyIndicator {
                            visible: root.busy === del.modelData.id
                            running: visible
                            Layout.preferredWidth: Kirigami.Units.iconSizes.small
                            Layout.preferredHeight: Kirigami.Units.iconSizes.small
                        }
                        Kirigami.Icon {
                            source: "checkmark"
                            visible: del.current
                            Layout.preferredWidth: Kirigami.Units.iconSizes.small
                            Layout.preferredHeight: Kirigami.Units.iconSizes.small
                        }
                    }
                }
            }

            // ── Boost ──
            RowLayout {
                visible: root.st !== null
                Layout.fillWidth: true
                Layout.topMargin: Kirigami.Units.smallSpacing
                PC3.Button {
                    icon.name: "arrow-up-double"
                    text: "Boost 30 s"
                    Layout.fillWidth: true
                    onClicked: root.run(["boost", "30"])
                }
                PC3.Button {
                    text: "5 min"
                    Layout.fillWidth: true
                    onClicked: root.run(["boost", "300"])
                }
                PC3.Button {
                    icon.name: "media-playback-stop"
                    text: "Stop"
                    enabled: root.st !== null && (root.st.mode === "boost" || root.st.mode === "manual")
                    Layout.fillWidth: true
                    onClicked: root.run(["auto"])
                }
            }

            // ── Rules ──
            PC3.ToolButton {
                visible: root.st !== null
                Layout.fillWidth: true
                Layout.topMargin: Kirigami.Units.smallSpacing
                icon.name: root.rulesOpen ? "go-up" : "go-down"
                text: "Automation rules (" + root.ruleList.length + ")"
                onClicked: { root.rulesOpen = !root.rulesOpen; if (!root.rulesOpen) root.adding = false; }
            }

            PC3.Label {
                visible: root.rulesOpen && root.ruleList.length === 0
                text: "No rules yet – add one below."
                opacity: 0.7
                Layout.leftMargin: Kirigami.Units.largeSpacing
            }

            Repeater {
                model: root.rulesOpen ? root.ruleList : []
                delegate: RowLayout {
                    id: rr
                    required property var modelData
                    required property int index
                    readonly property bool active: root.st !== null && root.st.automation && root.st.auto_rule === index
                    Layout.fillWidth: true
                    Layout.leftMargin: Kirigami.Units.smallSpacing
                    spacing: Kirigami.Units.smallSpacing
                    PC3.Label {
                        text: (rr.index + 1) + "."
                        opacity: 0.6
                        Layout.preferredWidth: Kirigami.Units.gridUnit
                    }
                    Kirigami.Icon {
                        source: rr.modelData.kind === "time" ? "clock" : "system-run-symbolic"
                        Layout.preferredWidth: Kirigami.Units.iconSizes.small
                        Layout.preferredHeight: Kirigami.Units.iconSizes.small
                    }
                    PC3.Label {
                        text: root.ruleText(rr.modelData) + "  →  " + root.profLabel(rr.modelData.profile)
                        font.bold: rr.active
                        color: rr.active ? Kirigami.Theme.positiveTextColor : Kirigami.Theme.textColor
                        elide: Text.ElideRight
                        Layout.fillWidth: true
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 10
                    }
                    PC3.ToolButton {
                        icon.name: "go-up"
                        display: QQC2.AbstractButton.IconOnly
                        enabled: rr.index > 0
                        onClicked: root.run(["rule", "up", rr.index + 1])
                        QQC2.ToolTip.text: "Higher priority"
                        QQC2.ToolTip.visible: hovered
                    }
                    PC3.ToolButton {
                        icon.name: "go-down"
                        display: QQC2.AbstractButton.IconOnly
                        enabled: rr.index < root.ruleList.length - 1
                        onClicked: root.run(["rule", "down", rr.index + 1])
                        QQC2.ToolTip.text: "Lower priority"
                        QQC2.ToolTip.visible: hovered
                    }
                    PC3.ToolButton {
                        icon.name: "edit-delete"
                        display: QQC2.AbstractButton.IconOnly
                        onClicked: root.run(["rule", "del", rr.index + 1])
                        QQC2.ToolTip.text: "Delete rule"
                        QQC2.ToolTip.visible: hovered
                    }
                }
            }

            PC3.Button {
                visible: root.rulesOpen && !root.adding
                icon.name: "list-add"
                text: "Add rule"
                Layout.alignment: Qt.AlignLeft
                Layout.leftMargin: Kirigami.Units.smallSpacing
                onClicked: { root.addKind = 0; root.adding = true; }
            }

            // Form is only created while open (no hidden ComboBoxes → no layout loops)
            Loader {
                active: root.rulesOpen && root.adding
                visible: active
                Layout.fillWidth: true
                sourceComponent: Component {
                    GridLayout {
                            Layout.fillWidth: true
                        Layout.leftMargin: Kirigami.Units.smallSpacing
                        columns: 2
                        columnSpacing: Kirigami.Units.largeSpacing
                        rowSpacing: Kirigami.Units.smallSpacing

                        PC3.Label { text: "When" }
                        PC3.ComboBox {
                            id: kind
                            onCurrentIndexChanged: root.addKind = currentIndex
                            implicitWidth: Kirigami.Units.gridUnit * 10
                            model: ["Time of day", "Program is running"]
                            Layout.fillWidth: true
                        }

                        PC3.Label { text: "Time"; visible: kind.currentIndex === 0 }
                        RowLayout {
                            visible: kind.currentIndex === 0
                            Layout.fillWidth: true
                            PC3.TextField {
                                id: fromField
                                placeholderText: "22:00"
                                validator: RegularExpressionValidator { regularExpression: /^([01]?[0-9]|2[0-3]):[0-5][0-9]$/ }
                                Layout.preferredWidth: Kirigami.Units.gridUnit * 4
                            }
                            PC3.Label { text: "to" }
                            PC3.TextField {
                                id: toField
                                placeholderText: "07:00"
                                validator: RegularExpressionValidator { regularExpression: /^([01]?[0-9]|2[0-3]):[0-5][0-9]$/ }
                                Layout.preferredWidth: Kirigami.Units.gridUnit * 4
                            }
                            Item { Layout.fillWidth: true }
                        }

                        PC3.Label { text: "Days"; visible: kind.currentIndex === 0 }
                        PC3.ComboBox {
                            id: daysBox
                            implicitWidth: Kirigami.Units.gridUnit * 10
                            visible: kind.currentIndex === 0
                            model: ["Every day", "Mon–Fri", "Sat–Sun"]
                            Layout.fillWidth: true
                        }

                        PC3.Label { text: "Program"; visible: kind.currentIndex === 1 }
                        PC3.TextField {
                            id: progField
                            visible: kind.currentIndex === 1
                            placeholderText: "e.g. cs2, blender, *.exe, @steam"
                            validator: RegularExpressionValidator { regularExpression: /^[^\s"\\]{1,64}$/ }
                            Layout.fillWidth: true
                        }

                        PC3.Label { text: "Profile" }
                        PC3.ComboBox {
                            id: profBox
                            implicitWidth: Kirigami.Units.gridUnit * 10
                            model: root.profileList
                            textRole: "label"
                            Layout.fillWidth: true
                        }

                        Item { implicitWidth: 1 }
                        RowLayout {
                            PC3.Button {
                                icon.name: "list-add"
                                text: "Add"
                                enabled: profBox.currentIndex >= 0 && (kind.currentIndex === 0
                                         ? fromField.acceptableInput && toField.acceptableInput
                                         : progField.acceptableInput)
                                onClicked: {
                                    const prof = root.profileList[profBox.currentIndex].id;
                                    if (kind.currentIndex === 0) {
                                        const days = ["", "mon-fri", "sat-sun"][daysBox.currentIndex];
                                        root.run(["rule", "add", "time", fromField.text, toField.text, prof].concat(days ? [days] : []));
                                    } else {
                                        root.run(["rule", "add", "program", progField.text, prof]);
                                    }
                                    fromField.text = ""; toField.text = ""; progField.text = "";
                                    root.adding = false;
                                }
                            }
                            PC3.Button {
                                text: "Cancel"
                                onClicked: root.adding = false
                            }
                        }
                    }                }
            }

            PC3.Label {
                visible: root.rulesOpen
                text: root.adding && root.addKind === 1
                      ? "Process name as shown in System Monitor. * is a wildcard, @steam matches any Steam game."
                      : "The first matching rule wins. Without a match, the profile you picked by hand applies. Picking a profile while a rule is active pauses the automation."
                font: Kirigami.Theme.smallFont
                opacity: 0.6
                wrapMode: Text.WordWrap
                Layout.fillWidth: true
                Layout.preferredWidth: Kirigami.Units.gridUnit * 10
                Layout.leftMargin: Kirigami.Units.smallSpacing
            }

            PC3.Label {
                visible: root.cmdErr !== ""
                text: root.cmdErr
                color: Kirigami.Theme.negativeTextColor
                wrapMode: Text.WordWrap
                Layout.fillWidth: true
                Layout.preferredWidth: Kirigami.Units.gridUnit * 10
            }

            Kirigami.Separator {
                visible: root.st !== null
                Layout.fillWidth: true
                Layout.topMargin: Kirigami.Units.smallSpacing
                Layout.bottomMargin: Kirigami.Units.smallSpacing
            }

            // ── Temperatures ──
            Repeater {
                model: root.st ? root.st.sensors : []
                delegate: RowLayout {
                    required property var modelData
                    Layout.fillWidth: true
                    PC3.Label {
                        text: root.nice(modelData.name)
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 7
                    }
                    PC3.ProgressBar {
                        from: 20
                        to: modelData.crit
                        value: modelData.temp === null ? 0 : modelData.temp
                        Layout.fillWidth: true
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 8
                    }
                    PC3.Label {
                        text: root.deg(modelData)
                        horizontalAlignment: Text.AlignRight
                        color: modelData.temp !== null && modelData.temp >= modelData.crit - 8
                               ? Kirigami.Theme.negativeTextColor : Kirigami.Theme.textColor
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 5
                    }
                }
            }

            Item { implicitHeight: Kirigami.Units.smallSpacing; visible: root.st !== null }

            // ── Fans ──
            Repeater {
                model: root.st ? root.st.fans : []
                delegate: RowLayout {
                    required property var modelData
                    Layout.fillWidth: true
                    PC3.Label {
                        text: root.fanName(modelData.name)
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 7
                    }
                    PC3.ProgressBar {
                        from: 0
                        to: 100
                        value: modelData.pct
                        Layout.fillWidth: true
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 8
                    }
                    PC3.Label {
                        text: modelData.unit === "RPM" && modelData.feedback !== null
                            ? modelData.feedback + " RPM" : modelData.pct + " %"
                        horizontalAlignment: Text.AlignRight
                        opacity: 0.85
                        Layout.preferredWidth: Kirigami.Units.gridUnit * 5
                    }
                }
            }
        }
    }
}
