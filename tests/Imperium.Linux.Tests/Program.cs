using Imperium.Core;
using Imperium.Linux;

// Plain console test harness (no test-framework NuGet dependency), same style
// as Imperium.Risk.Tests. Exit code 0 = all checks passed, 1 = a failure.
// Runs anywhere: AT-SPI facts are fake data; no desktop bus is touched
// (LinuxDispatcher is given a client factory that throws, which is exactly
// the headless/no-desktop path the CLI takes on a VM without AT-SPI).
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        // ---------- AtSpiMapper: role mapping ----------
        Check(AtSpiMapper.MapRoleName("push button") == "Button", "map push button -> Button", AtSpiMapper.MapRoleName("push button"));
        Check(AtSpiMapper.MapRoleName("password text") == "Edit", "map password text -> Edit", AtSpiMapper.MapRoleName("password text"));
        Check(AtSpiMapper.MapRoleName("password-text") == "Edit", "map password-text (nick) -> Edit", AtSpiMapper.MapRoleName("password-text"));
        Check(AtSpiMapper.MapRoleName("text") == "Edit", "map text -> Edit", AtSpiMapper.MapRoleName("text"));
        Check(AtSpiMapper.MapRoleName("combo box") == "ComboBox", "map combo box -> ComboBox", AtSpiMapper.MapRoleName("combo box"));
        Check(AtSpiMapper.MapRoleName("check box") == "CheckBox", "map check box -> CheckBox", AtSpiMapper.MapRoleName("check box"));
        Check(AtSpiMapper.MapRoleName("radio button") == "RadioButton", "map radio button -> RadioButton", AtSpiMapper.MapRoleName("radio button"));
        Check(AtSpiMapper.MapRoleName("hyperlink") == "Hyperlink", "map hyperlink -> Hyperlink", AtSpiMapper.MapRoleName("hyperlink"));
        Check(AtSpiMapper.MapRoleName("page tab") == "TabItem", "map page tab -> TabItem", AtSpiMapper.MapRoleName("page tab"));
        Check(AtSpiMapper.MapRoleName("application") == "Window", "map application -> Window", AtSpiMapper.MapRoleName("application"));
        Check(AtSpiMapper.MapRoleName("unknown-widget-thing") == "unknownwidgetthing", "unknown role passes through squashed", AtSpiMapper.MapRoleName("unknown-widget-thing"));

        // Role enum fallback (GetRoleName empty -> enum table).
        var byEnum = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/root",
            Role = 43, RoleName = string.Empty, Name = "OK", Depth = 1
        };
        Check(AtSpiMapper.ToUiRole(byEnum) == "Button",
            "role enum 43 (push button) maps to Button when GetRoleName empty", AtSpiMapper.ToUiRole(byEnum));

        // ---------- AtSpiMapper: password / input facts ----------
        var passwordEl = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/pw",
            Name = "Password", RoleName = "password text", Role = AtSpiMapper.RolePasswordText,
            States = new[] { "sensitive", "showing", "focusable" },
            HasEditableTextInterface = true, Depth = 2
        };
        Check(AtSpiMapper.IsPassword(passwordEl), "password-text role (enum 40) is password", "");
        Check(AtSpiMapper.IsInput(passwordEl), "password field is also an input", "");
        var pw2 = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/pw2",
            Name = "Password", RoleName = "password text", Role = 0,
            States = new[] { "sensitive", "showing" }, Depth = 2
        };
        Check(AtSpiMapper.IsPassword(pw2), "password text role name is password even with enum 0", "");
        Check(!AtSpiMapper.IsPassword(new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/x", Name = "Username", RoleName = "text", Role = 61, Depth = 1
        }), "plain text role is not password", "");

        var fillReq = new ImperiumRequest { Command = "set_value", Name = "Password", Text = "hunter2" };
        AtSpiMapper.FillResolvedFacts(fillReq, passwordEl);
        Check(fillReq.ResolvedIsPassword == true && fillReq.ResolvedIsInput == true
              && fillReq.ResolvedName == "Password" && fillReq.ResolvedRole == "Edit",
            "FillResolvedFacts sets password/input facts for the gate",
            $"pw={fillReq.ResolvedIsPassword} input={fillReq.ResolvedIsInput} role={fillReq.ResolvedRole}");

        // Gate verdicts driven by those facts (the shared cross-platform gate).
        Check(RiskClassifier.Classify(fillReq).Level == RiskLevel.Confirm,
            "set_value into AT-SPI password field Confirms (gate)", RiskClassifier.Classify(fillReq).Summary);

        var plainTextEl = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/search",
            Name = "Search", RoleName = "entry", Role = 79,
            States = new[] { "sensitive", "showing" },
            HasEditableTextInterface = true, Depth = 1
        };
        var typeReq = new ImperiumRequest { Command = "type", Name = "Search", Text = "halo" };
        AtSpiMapper.FillResolvedFacts(typeReq, plainTextEl);
        Check(typeReq.ResolvedIsPassword == false && typeReq.ResolvedIsInput == true,
            "editable entry: ResolvedIsPassword=false, ResolvedIsInput=true",
            $"pw={typeReq.ResolvedIsPassword} input={typeReq.ResolvedIsInput}");
        Check(RiskClassifier.Classify(typeReq).Level == RiskLevel.Safe,
            "type into verified non-password AT-SPI entry is Safe", RiskClassifier.Classify(typeReq).Summary);

        // A resolved input whose role is NOT password but names like one:
        // PasswordLabel regex still Confirms via the label.
        var labeledPw = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/x", Name = "Password", RoleName = "text", Role = 61,
            States = new[] { "sensitive" }, Depth = 1
        };
        var labeledReq = new ImperiumRequest { Command = "click", Name = "Password" };
        AtSpiMapper.FillResolvedFacts(labeledReq, labeledPw);
        Check(RiskClassifier.Classify(labeledReq).Level == RiskLevel.Safe,
            "clicking a 'Password' label element is Safe (password rule is for writes)", RiskClassifier.Classify(labeledReq).Summary);

        // ---------- AtSpiMapper: node mapping / filtering ----------
        var okButton = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/ok",
            Name = "OK", RoleName = "push button", Role = 43,
            States = new[] { "sensitive", "showing", "focusable" },
            Bounds = new RectInfo { X = 10, Y = 20, Width = 80, Height = 30 },
            ActionNames = new[] { "click", "press", "release" },
            HasActionInterface = true, Depth = 2
        };
        var okNode = AtSpiMapper.Map(okButton);
        Check(okNode != null && okNode.Role == "Button" && okNode.Name == "OK"
              && okNode.Enabled && okNode.Focusable && !okNode.Offscreen
              && okNode.Bounds.X == 10 && okNode.Bounds.Width == 80
              && okNode.IsPassword == null
              && okNode.Actions != null && okNode.Actions.Contains("click"),
            "Map: push button -> Button node with bounds/actions/enabled",
            okNode == null ? "(null)" : $"{okNode.Role}/{okNode.Name}/actions={string.Join(",", okNode.Actions ?? new())}");

        var boring = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/panel",
            Name = string.Empty, RoleName = "panel", Role = 39,
            States = new[] { "showing" }, Depth = 3
        };
        Check(AtSpiMapper.Map(boring) == null, "Map: unnamed non-interactive element filtered out", "");
        var rootEl = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/root",
            Name = "Notes", RoleName = "application", Role = 75, Depth = 0
        };
        Check(AtSpiMapper.Map(rootEl) != null && AtSpiMapper.Map(rootEl)!.Role == "Window",
            "Map: depth-0 application root always kept as Window", "");

        var deadEl = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/dead",
            Name = "Gone", RoleName = "push button", Role = 43,
            States = new[] { "defunct" },
            HasActionInterface = true, Depth = 1
        };
        var deadNode = AtSpiMapper.Map(deadEl);
        Check(deadNode != null && deadNode.Offscreen && !deadNode.Enabled,
            "Map: defunct element is offscreen+disabled", deadNode == null ? "(null)" : $"off={deadNode.Offscreen} en={deadNode.Enabled}");

        // ---------- LinuxDispatcher gate (no desktop: factory throws) ----------
        var dispatcher = new LinuxDispatcher(() =>
            throw new AtSpiClient.AtSpiException("no_atspi_bus", "fake: no desktop in test"),
            new PolicyConfig { RequireConfirmation = true });

        // Block stays block.
        var blocked = dispatcher.Dispatch(new ImperiumRequest { Command = "shutdown" });
        Check(!blocked.Ok && blocked.Code == "blocked",
            "dispatcher: shutdown Blocked (never_for_agent)", $"code={blocked.Code}");

        var blocked2 = dispatcher.Dispatch(new ImperiumRequest { Command = "unknown_xyz" });
        Check(!blocked2.Ok && blocked2.Code == "blocked",
            "dispatcher: unknown command Blocked (fail-closed)", $"code={blocked2.Code}");

        // Confirm refused honestly WITHOUT executing: dangerous label click.
        var confirm = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
        Check(!confirm.Ok && confirm.Code == "confirmation_required" && !string.IsNullOrEmpty(confirm.PendingId),
            "dispatcher: dangerous click -> confirmation_required (not executed)",
            $"code={confirm.Code} pending={confirm.PendingId}");

        // UX fix: while that pending is active, READ-ONLY commands keep
        // running; writes stay frozen. status is read-only -> allowed.
        var readDuring = dispatcher.Dispatch(new ImperiumRequest { Command = "status" });
        Check(readDuring.Ok,
            "dispatcher: read-only 'status' runs while pending active (UX fix)", $"code={readDuring.Code}");
        // A write verdict while pending: busy (Confirm) — never executed.
        var writeDuring = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
        Check(!writeDuring.Ok && writeDuring.Code == "busy",
            "dispatcher: write while pending is busy (not executed)", $"code={writeDuring.Code}");
        // cancel_pending by a NON-owner is refused; by owner/no-owner cancels.
        var wrongAgent = dispatcher.Dispatch(new ImperiumRequest { Command = "cancel_pending", PendingId = confirm.PendingId, AgentId = "agent-B" });
        Check(wrongAgent.Ok,
            "dispatcher: ownerless pending cancellable by exact id (legacy, no owner recorded)", $"code={wrongAgent.Code} ok={wrongAgent.Ok}");
        var afterCancel = dispatcher.Dispatch(new ImperiumRequest { Command = "pending_status", PendingId = confirm.PendingId });
        Check(afterCancel.Ok && afterCancel.PendingStatus == "cancelled",
            "dispatcher: cancel_pending marks own pending cancelled (never executed)", $"st={afterCancel.PendingStatus}");
        // Re-create a pending with an owner for the not_owner checks below
        // and for the stop-cancel flow that follows.
        var confirm2 = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true, AgentId = "agent-A" });
        Check(!confirm2.Ok && confirm2.Code == "confirmation_required",
            "dispatcher: owned dangerous click stored again for cancel tests", $"code={confirm2.Code}");
        var notOwner = dispatcher.Dispatch(new ImperiumRequest { Command = "cancel_pending", PendingId = confirm2.PendingId, AgentId = "agent-B" });
        Check(!notOwner.Ok && notOwner.Code == "not_owner",
            "dispatcher: other agent cancel refused (not_owner)", $"code={notOwner.Code}");
        var ownerCancel = dispatcher.Dispatch(new ImperiumRequest { Command = "cancel_pending", PendingId = confirm2.PendingId, AgentId = "agent-A" });
        Check(ownerCancel.Ok && ownerCancel.Code == "cancelled",
            "dispatcher: owner cancels own pending without physical approval", $"code={ownerCancel.Code}");
        // Fresh pending for the stop-cancel flow below.
        var confirm3 = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
        _ = confirm3;

        // pending_status lookup works while pending (and cannot approve).
        var status = dispatcher.Dispatch(new ImperiumRequest { Command = "pending_status", PendingId = confirm3.PendingId });
        Check(status.Ok && status.PendingStatus == "pending",
            "dispatcher: pending_status lookup allowed while pending active", $"ok={status.Ok} st={status.PendingStatus}");

        // stop cancels the pending and unfreezes.
        var stopped = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });
        Check(stopped.Ok, "dispatcher: stop allowed while pending", $"ok={stopped.Ok} code={stopped.Code}");
        var afterStop = dispatcher.Dispatch(new ImperiumRequest { Command = "status" });
        Check(afterStop.Ok, "dispatcher: gate open again after stop-cancel", $"ok={afterStop.Ok}");

        // Confirm via password facts: set_value with password label (resolution
        // fails -- no desktop -- so Resolved* stay blank; the label regex in
        // the classifier must still Confirm, never execute).
        var pwConfirm = dispatcher.Dispatch(new ImperiumRequest { Command = "set_value", Name = "Password", Text = "hunter2" });
        Check(!pwConfirm.Ok && pwConfirm.Code == "confirmation_required",
            "dispatcher: set_value into 'Password' Confirms (label rule, no desktop needed)",
            $"code={pwConfirm.Code} err={pwConfirm.Error}");
        Check(pwConfirm.Error == null || !pwConfirm.Error.Contains("hunter2"),
            "dispatcher: Confirm response never echoes typed text", pwConfirm.Error ?? "");
        // Clean up so later checks are not frozen.
        _ = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });

        // Safe but unsupported-on-this-minimal-executor commands refuse honestly.
        var unsupported = dispatcher.Dispatch(new ImperiumRequest { Command = "launch", App = "xterm" });
        Check(!unsupported.Ok && (unsupported.Code == "confirmation_required" || unsupported.Code == "unsupported_on_linux"),
            "dispatcher: launch never executes on Linux executor (Confirm or unsupported)",
            $"code={unsupported.Code}");
        _ = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });

        // Snapshot with no desktop: honest atspi_unavailable instead of hang.
        var snap = dispatcher.Dispatch(new ImperiumRequest { Command = "snapshot" });
        Check(!snap.Ok && (snap.Code == "no_atspi_bus" || snap.Code == "atspi_unavailable" || snap.Code == "target_not_found"),
            "dispatcher: snapshot without desktop refuses honestly (no hang)",
            $"code={snap.Code} err={snap.Error}");

        // Opt-in panel OFF (default): Confirm must NOT pend; without a
        // desktop it fails later (target/unavailable), never as
        // confirmation_required. Block still blocks.
        var offDispatcher = new LinuxDispatcher(() =>
            throw new AtSpiClient.AtSpiException("no_atspi_bus", "fake: no desktop in test"),
            new PolicyConfig());
        var offConfirm = offDispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
        Check(offConfirm.Code != "confirmation_required" && string.IsNullOrEmpty(offConfirm.PendingId),
            "dispatcher(panel-off): dangerous click does not pend (no panel by default)",
            $"code={offConfirm.Code} pending={offConfirm.PendingId}");
        var offBlocked = offDispatcher.Dispatch(new ImperiumRequest { Command = "shutdown" });
        Check(!offBlocked.Ok && offBlocked.Code == "blocked",
            "dispatcher(panel-off): shutdown still Blocked", $"code={offBlocked.Code}");

        // ---------- Finding 8: D-Bus header decode with example bytes ----------
        var example = BuildExampleReply();
        var (hdr, consumed) = DbusConnection.DecodeMessage(example);
        Check(hdr.Type == DbusConnection.DbusMessageType.MethodReturn && hdr.Serial == 5,
            "dbus: fixed header type/serial decoded from example bytes (serial at offset 12)",
            $"type={hdr.Type} serial={hdr.Serial}");
        Check(hdr.ReplySerial == 42u,
            "dbus: REPLY_SERIAL field code 5 decoded", $"reply_serial={hdr.ReplySerial}");
        Check(hdr.Destination == "org.a11y.atspi.Registry",
            "dbus: DESTINATION field code 6 decoded", hdr.Destination ?? "(null)");
        Check(hdr.Signature == "s",
            "dbus: SIGNATURE field code 8 decoded", hdr.Signature ?? "(null)");
        Check(hdr.ErrorName == null,
            "dbus: ERROR_NAME (code 4) absent in a MethodReturn example", hdr.ErrorName ?? "(null)");
        Check(consumed == example.Length,
            "dbus: consumed == full message length (body offset = align8(16+header_length))",
            $"consumed={consumed} len={example.Length} headerLen={hdr.HeaderLength}");
        Check(hdr.BodyLength == 10u, "dbus: body_length decoded from offset 8", $"bodyLen={hdr.BodyLength}");
        // header_length must EXCLUDE padding: total = 16 + headerLen + pad + 10.
        int padBytes = (8 - ((16 + (int)hdr.HeaderLength) % 8)) % 8;
        Check(example.Length == 16 + (int)hdr.HeaderLength + padBytes + (int)hdr.BodyLength,
            "dbus: header_length excludes body-start padding",
            $"len={example.Length} headerLen={hdr.HeaderLength} pad={padBytes} body={hdr.BodyLength}");
        // Round-trip: encode a method call, decode it back, field codes must
        // be spec codes (PATH=1, INTERFACE=2, MEMBER=3, DESTINATION=6, SIGNATURE=8).
        var callBytes = DbusConnection.EncodeMessage(
            DbusConnection.DbusMessageType.MethodCall, 7,
            new[]
            {
                new DbusConnection.HeaderField { Code = 1, Value = DbusConnection.DbusValue.FromObjectPath("/org/a11y/atspi/registry") },
                new DbusConnection.HeaderField { Code = 2, Value = DbusConnection.DbusValue.FromString("org.a11y.atspi.Registry") },
                new DbusConnection.HeaderField { Code = 3, Value = DbusConnection.DbusValue.FromString("GetChildren") },
                new DbusConnection.HeaderField { Code = 6, Value = DbusConnection.DbusValue.FromString("org.a11y.atspi.Registry") },
                new DbusConnection.HeaderField { Code = 8, Value = DbusConnection.DbusValue.FromSignature("s") },
            },
            Array.Empty<byte>());
        var (callHdr, callConsumed) = DbusConnection.DecodeMessage(callBytes);
        Check(callHdr.Type == DbusConnection.DbusMessageType.MethodCall && callHdr.Serial == 7
              && callConsumed == callBytes.Length,
            "dbus: EncodeMessage round-trips header (type/serial/length)",
            $"type={callHdr.Type} serial={callHdr.Serial} consumed={callConsumed}/{callBytes.Length}");
        Check(callHdr.Fields.Select(f => f.Code).SequenceEqual(new byte[] { 1, 2, 3, 6, 8 }),
            "dbus: encode uses spec field codes PATH=1 INTERFACE=2 MEMBER=3 DESTINATION=6 SIGNATURE=8",
            string.Join(",", callHdr.Fields.Select(f => f.Code)));
        Check(callHdr.Destination == "org.a11y.atspi.Registry" && callHdr.Signature == "s",
            "dbus: encoded DESTINATION(6)/SIGNATURE(8) decode back", $"{callHdr.Destination}/{callHdr.Signature}");

        // ---------- Finding 8: AT-SPI spec surface ----------
        // (Static source check is not needed; the mapping below proves the
        // method-based reads feed the same facts the mapper consumes.)
        // Live at-spi2-core 2.52 (gdbus introspect, gedit GTK): Registry has
        // only RegisterEvent/DeregisterEvent/GetRegisteredEvents; the desktop
        // root is the constant /org/a11y/atspi/accessible/root on
        // org.a11y.atspi.Registry, and applications are its GetChildren.
        Check(AtSpiClient.DesktopRootObjectPath == "/org/a11y/atspi/accessible/root",
            "atspi: desktop root is the constant /org/a11y/atspi/accessible/root (no Registry.GetRoot)",
            AtSpiClient.DesktopRootObjectPath);
        Check(AtSpiClient.DesktopRootBusName == "org.a11y.atspi.Registry",
            "atspi: desktop root bus is org.a11y.atspi.Registry (Accessible.GetChildren there = applications)",
            AtSpiClient.DesktopRootBusName);
        Check(AtSpiStateNames.NameOf(23) == "sensitive", "atspi: STATE enum 23 -> sensitive", AtSpiStateNames.NameOf(23));
        Check(AtSpiStateNames.NameOf(24) == "showing", "atspi: STATE enum 24 -> showing", AtSpiStateNames.NameOf(24));
        Check(AtSpiStateNames.NameOf(11) == "focusable", "atspi: STATE enum 11 -> focusable", AtSpiStateNames.NameOf(11));
        Check(AtSpiStateNames.NameOf(6) == "defunct", "atspi: STATE enum 6 -> defunct", AtSpiStateNames.NameOf(6));
        Check(AtSpiStateNames.NameOf(9999) == string.Empty, "atspi: unknown STATE enum -> empty (never matches)", AtSpiStateNames.NameOf(9999));
        // A fake element built from method facts (GetState au decoded to
        // names) must map identically to the old GetStateSet fake.
        var propStates = new[] { 23u, 24u, 11u }.Select(AtSpiStateNames.NameOf).ToArray();
        var propEl = new AtSpiElementData
        {
            BusName = ":1.1", ObjectPath = "/org/a11y/atspi/accessible/ok2",
            Name = "OK", RoleName = "push button", Role = 43,
            States = propStates, Depth = 2
        };
        var propNode = AtSpiMapper.Map(propEl);
        Check(propNode != null && propNode.Enabled && propNode.Focusable && !propNode.Offscreen,
            "atspi: GetState (au) -> names -> enabled/focusable/on-screen node",
            propNode == null ? "(null)" : $"en={propNode.Enabled} foc={propNode.Focusable} off={propNode.Offscreen}");

        // ---------- Finding 11: Linux id-only target never matches ----------
        var idOnly = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Id = 1 });
        Check(!idOnly.Ok && (idOnly.Code == "confirmation_required" || idOnly.Code == "target_not_found" || idOnly.Code == "pending_active"),
            "F11 linux: id-only click never executes/matches arbitrary element (fail-closed)",
            $"code={idOnly.Code} err={idOnly.Error}");
        _ = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });

        // ---------- Finding 7 (Linux): launch detail in Confirm response ----------
        var launchConfirm = dispatcher.Dispatch(new ImperiumRequest
        {
            Command = "launch", App = "powershell.exe", Args = "-EncodedCommand evil"
        });
        Check(!launchConfirm.Ok && launchConfirm.Code == "confirmation_required"
              && launchConfirm.Error != null && launchConfirm.Error.Contains("-EncodedCommand evil"),
            "F7 linux: launch Confirm error shows app+args detail (agent Reason not trusted)",
            launchConfirm.Error ?? "(null)");
        _ = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });

        // ---------- Adversarial DeepSeek review 7: Linux enforces
        // PolicyConfig exactly like Windows (fake AT-SPI transport) ----------
        {
            // Fake AT-SPI tree: one application on bus ":1.42" with elements
            // mirroring the mapper fixtures above (OK push button + a
            // password field). The transport answers the exact D-Bus calls
            // AtSpiClient makes (Properties.Get Name, GetRole/GetRoleName/
            // GetState/GetInterfaces, GetChildren on the desktop root and
            // the app root, GetExtents, GetNActions/GetActionName/DoAction,
            // SetTextContents).
            var fake = new AtSpiClient.FakeTransport();
            string appBus = ":1.42", appPath = "/org/a11y/atspi/accessible/app42";
            string okPath = "/org/a11y/atspi/accessible/app42/ok";
            string pwPath = "/org/a11y/atspi/accessible/app42/pw";
            string delPath = "/org/a11y/atspi/accessible/app42/del";
            DbusConnection.DbusValue S(string v) => DbusConnection.DbusValue.FromString(v);
            DbusConnection.DbusValue U(uint v) => DbusConnection.DbusValue.FromUInt32(v);
            DbusConnection.DbusValue B(bool v) => new() { Signature = "b", Value = v };
            DbusConnection.DbusValue Ref(string b, string p) =>
                new() { Signature = "(so)", Value = new List<DbusConnection.DbusValue> { S(b), S(p) } };
            DbusConnection.DbusValue Arr(params DbusConnection.DbusValue[] items) =>
                new() { Signature = "av", Value = items };
            fake.Handler = (bus, path, member) => member switch
            {
                "Get" when path == appPath => new[] { S("blockedapp") },
                "Get" when path == okPath => new[] { S("GoodBtn") },
                "Get" when path == pwPath => new[] { S("Password") },
                "Get" when path == delPath => new[] { S("Delete") },
                "GetRoleName" when path == appPath => new[] { S("application") },
                "GetRoleName" when path == okPath || path == delPath => new[] { S("push button") },
                "GetRoleName" when path == pwPath => new[] { S("password text") },
                "GetRole" when path == appPath => new[] { U(75) },
                "GetRole" when path == okPath || path == delPath => new[] { U(43) },
                "GetRole" when path == pwPath => new[] { U(AtSpiMapper.RolePasswordText) },
                "GetState" when path == appPath => new[] { Arr(U(23)) },
                "GetState" => new[] { Arr(U(23), U(24), U(11)) },
                "GetInterfaces" when path == okPath || path == delPath =>
                    new[] { Arr(S("org.a11y.atspi.Action")) },
                "GetInterfaces" when path == pwPath =>
                    new[] { Arr(S("org.a11y.atspi.EditableText")) },
                "GetInterfaces" => new[] { Arr() },
                "GetChildren" when path == AtSpiClient.DesktopRootObjectPath =>
                    new[] { Arr(Ref(appBus, appPath)) },
                "GetChildren" when path == appPath =>
                    new[] { Arr(Ref(appBus, okPath), Ref(appBus, pwPath), Ref(appBus, delPath)) },
                "GetChildren" => new[] { Arr() },
                "GetExtents" when path == okPath =>
                    new[] { new DbusConnection.DbusValue
                    {
                        Signature = "(iiii)",
                        Value = new List<DbusConnection.DbusValue>
                        {
                            DbusConnection.DbusValue.FromInt32(10), DbusConnection.DbusValue.FromInt32(20),
                            DbusConnection.DbusValue.FromInt32(80), DbusConnection.DbusValue.FromInt32(30)
                        }
                    } },
                "GetNActions" => new[] { DbusConnection.DbusValue.FromInt32(1) },
                "GetActionName" => new[] { S("click") },
                "DoAction" => new[] { B(true) },
                "SetTextContents" => Array.Empty<DbusConnection.DbusValue>(),
                _ => Array.Empty<DbusConnection.DbusValue>()
            };

            // BlockedApps on the element's own application: click refuses
            // policy_blocked and NEVER executes (no DoAction call).
            var blockedPolicy = new PolicyConfig { BlockedApps = new() { "blockedapp" } };
            var linuxBlocked = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), blockedPolicy);
            int doActionsBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var blockedClick = linuxBlocked.Dispatch(new ImperiumRequest
            {
                Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true
            });
            Check(!blockedClick.Ok && blockedClick.Code == "policy_blocked"
                  && fake.Calls.Count(c => c.Member == "DoAction") == doActionsBefore,
                "DS-7 linux: BlockedApps (element's app) refuses click, DoAction never called",
                $"code={blockedClick.Code} err={blockedClick.Error} doActions={fake.Calls.Count(c => c.Member == "DoAction") - doActionsBefore}");

            // ClickOnlyApps: text input refused, click allowed.
            var clickOnlyPolicy = new PolicyConfig { ClickOnlyApps = new() { "blockedapp" } };
            var linuxClickOnly = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), clickOnlyPolicy);
            var textBlocked = linuxClickOnly.Dispatch(new ImperiumRequest
            {
                Command = "set_value", Name = "Password", Text = "hunter2"
            });
            Check(!textBlocked.Ok && (textBlocked.Code == "policy_blocked" || textBlocked.Code == "confirmation_required"),
                "DS-7 linux: ClickOnlyApps refuses text/key input (password also Confirms; never executed)",
                $"code={textBlocked.Code}");

            // Clean policy: the same click executes through the fake bus.
            var cleanPolicy = new PolicyConfig();
            var linuxClean = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), cleanPolicy);
            int cleanDoBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var cleanClick = linuxClean.Dispatch(new ImperiumRequest
            {
                Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true
            });
            Check(cleanClick.Ok && fake.Calls.Count(c => c.Member == "DoAction") > cleanDoBefore,
                "DS-7 linux: clean policy executes click via fake AT-SPI (DoAction called)",
                $"ok={cleanClick.Ok} code={cleanClick.Code} err={cleanClick.Error}");

            // RequireApproval: unlisted app refuses even a clean click.
            var requirePolicy = new PolicyConfig { RequireApproval = true, AllowedApps = new() { "otherapp" } };
            var linuxRequire = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), requirePolicy);
            var requireClick = linuxRequire.Dispatch(new ImperiumRequest
            {
                Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true
            });
            Check(!requireClick.Ok && requireClick.Code == "policy_blocked",
                "DS-7 linux: RequireApproval refuses unlisted application",
                $"code={requireClick.Code} err={requireClick.Error}");
        }

        Console.WriteLine($"TESTS: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    // ---------- Finding 8: D-Bus wire codec (example bytes) ----------
    // Hand-built fixtures from the D-Bus 1.0 spec (§4.1 fixed header,
    // §5.1 field codes). A MethodReturn reply for serial 5 with
    // REPLY_SERIAL=42 (code 5), DESTINATION="org.a11y.atspi.Registry"
    // (code 6), SIGNATURE="s" (code 8), body = string "hello".
    private static byte[] BuildExampleReply()
    {
        // Fixed header: 'l', type=2 (MethodReturn), flags=0, version=1,
        // header_length u32, body_length u32, serial u32.
        // Body: string "hello" = len(5) u32 + bytes + NUL = 10 bytes.
        // Fields array: each field is align8'd STRUCT(code y, variant v).
        var fields = new List<(byte Code, DbusConnection.DbusValue Val)>
        {
            (5, DbusConnection.DbusValue.FromUInt32(42)),                    // REPLY_SERIAL
            (6, DbusConnection.DbusValue.FromString("org.a11y.atspi.Registry")), // DESTINATION
            (8, DbusConnection.DbusValue.FromSignature("s")),                // SIGNATURE
        };
        // Encode fields manually here (independent of production encoder):
        // field = code(1) + variant-signature 'g' + contained value,
        // each field aligned to 8 from message start (offset 16).
        var arr = new List<byte>();
        void Align8() { while ((16 + arr.Count) % 8 != 0) arr.Add(0); }
        void PutString(string s)
        {
            var b = System.Text.Encoding.UTF8.GetBytes(s);
            arr.AddRange(System.BitConverter.GetBytes((uint)b.Length));
            arr.AddRange(b); arr.Add(0);
        }
        foreach (var (code, val) in fields)
        {
            Align8();
            arr.Add(code);
            // variant signature: len byte + sig bytes + NUL
            var sig = System.Text.Encoding.ASCII.GetBytes(val.Signature);
            arr.Add((byte)sig.Length); arr.AddRange(sig); arr.Add(0);
            if (val.Signature == "u")
            {
                while (arr.Count % 4 != 0) arr.Add(0);
                arr.AddRange(System.BitConverter.GetBytes(val.AsUInt32()));
            }
            else if (val.Signature == "s") PutString(val.AsString() ?? "");
            else if (val.Signature == "g")
            {
                var g = System.Text.Encoding.ASCII.GetBytes(val.AsString() ?? "");
                arr.Add((byte)g.Length); arr.AddRange(g); arr.Add(0);
            }
        }
        // header_length counts ONLY the array (no trailing padding).
        uint headerLen = (uint)arr.Count;
        var body = new List<byte>();
        var hb = System.Text.Encoding.UTF8.GetBytes("hello");
        body.AddRange(System.BitConverter.GetBytes((uint)hb.Length));
        body.AddRange(hb); body.Add(0); // 10 bytes
        var msg = new List<byte>();
        msg.Add((byte)'l'); msg.Add(2); msg.Add(0); msg.Add(1);
        msg.AddRange(System.BitConverter.GetBytes((uint)body.Count)); // bytes 4..7 body_length
        msg.AddRange(System.BitConverter.GetBytes(5u));          // bytes 8..11 serial
        msg.AddRange(System.BitConverter.GetBytes(headerLen));   // bytes 12..15 fields array length
        msg.AddRange(arr);
        while (msg.Count % 8 != 0) msg.Add(0); // padding (not in header_length)
        msg.AddRange(body);
        return msg.ToArray();
    }

    private static void Check(bool ok, string name, string detail)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine($"PASS {name}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"FAIL {name}: {detail}");
        }
    }
}
