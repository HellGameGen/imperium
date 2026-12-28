using System.Text;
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

        // Safe-but-unsupported commands stay behind the gate while the panel is
        // enabled: launch with an app is Confirm, so it must neither execute nor
        // be downgraded to unsupported_on_linux.
        var unsupported = dispatcher.Dispatch(new ImperiumRequest { Command = "launch", App = "xterm" });
        Check(!unsupported.Ok && unsupported.Code == "confirmation_required"
              && !string.IsNullOrEmpty(unsupported.PendingId),
            "dispatcher: launch with app stays at confirmation_required (never executes or reaches unsupported_on_linux)",
            $"ok={unsupported.Ok} code={unsupported.Code} pending={unsupported.PendingId}");
        _ = dispatcher.Dispatch(new ImperiumRequest { Command = "stop" });

        // Snapshot with no desktop: honest atspi_unavailable instead of hang.
        var snap = dispatcher.Dispatch(new ImperiumRequest { Command = "snapshot" });
        Check(!snap.Ok && (snap.Code == "no_atspi_bus" || snap.Code == "atspi_unavailable" || snap.Code == "target_not_found"),
            "dispatcher: snapshot without desktop refuses honestly (no hang)",
            $"code={snap.Code} err={snap.Error}");

        // Opt-in panel OFF (default): a Confirm-classified action is downgraded
        // and proceeds to the normal downstream checks instead of being stored
        // as a pending. It must therefore fail at the NEXT stage (the policy
        // gate refuses to act blind with no resolved desktop process), not at
        // confirmation_required — and no pending record may be left behind.
        // Block still blocks.
        var offDispatcher = new LinuxDispatcher(() =>
            throw new AtSpiClient.AtSpiException("no_atspi_bus", "fake: no desktop in test"),
            new PolicyConfig());
        var offConfirm = offDispatcher.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
        var offActive = offDispatcher.PendingStore.Active(DateTimeOffset.UtcNow);
        Check(!offConfirm.Ok && offConfirm.Code == "policy_blocked"
              && string.IsNullOrEmpty(offConfirm.PendingId) && string.IsNullOrEmpty(offConfirm.PendingStatus)
              && offActive == null
              && offConfirm.Error != null && offConfirm.Error.Contains("fail-closed policy"),
            "dispatcher(panel-off): dangerous click passes the gate to the downstream fail-closed policy check; no pending stored",
            $"ok={offConfirm.Ok} code={offConfirm.Code} pending={offConfirm.PendingId} active={offActive?.Id} err={offConfirm.Error}");
        var offBlocked = offDispatcher.Dispatch(new ImperiumRequest { Command = "shutdown" });
        Check(!offBlocked.Ok && offBlocked.Code == "blocked" && string.IsNullOrEmpty(offBlocked.PendingId),
            "dispatcher(panel-off): shutdown still Blocked", $"code={offBlocked.Code} pending={offBlocked.PendingId}");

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
        // RequireConfirmation is on for `dispatcher` and there is no desktop,
        // so the unresolved id-only click must produce an exact Confirm pending
        // (not a different refusal code that would hide whether it was gated).
        var idOnly = dispatcher.Dispatch(new ImperiumRequest { Command = "click", Id = 1 });
        Check(!idOnly.Ok && idOnly.Code == "confirmation_required" && !string.IsNullOrEmpty(idOnly.PendingId)
              && idOnly.PendingStatus == "pending",
            "F11 linux: id-only click never executes/matches arbitrary element (fail-closed Confirm pending)",
            $"code={idOnly.Code} pending={idOnly.PendingId} status={idOnly.PendingStatus} err={idOnly.Error}");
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

            // ClickOnlyApps: text input refused by policy (exact code — the
            // default panel-off policy downgrades the password Confirm, so
            // confirmation_required here would mean policy never ran), the
            // editable text is never written, and the same app's click passes
            // policy and reaches DoAction.
            var clickOnlyPolicy = new PolicyConfig { ClickOnlyApps = new() { "blockedapp" } };
            var linuxClickOnly = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), clickOnlyPolicy);
            int clickOnlySetsBefore = fake.Calls.Count(c => c.Member == "SetTextContents");
            int clickOnlyDoBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var textBlocked = linuxClickOnly.Dispatch(new ImperiumRequest
            {
                Command = "set_value", Name = "Password", Text = "hunter2"
            });
            Check(!textBlocked.Ok && textBlocked.Code == "policy_blocked"
                  && textBlocked.Error != null && textBlocked.Error.Contains("click-only")
                  && string.IsNullOrEmpty(textBlocked.PendingId)
                  && fake.Calls.Count(c => c.Member == "SetTextContents") == clickOnlySetsBefore
                  && fake.Calls.Count(c => c.Member == "DoAction") == clickOnlyDoBefore
                  && (textBlocked.Error ?? string.Empty).IndexOf("hunter2", StringComparison.Ordinal) < 0,
                "DS-7 linux: ClickOnlyApps refuses text/key input with policy_blocked, SetTextContents/DoAction never called",
                $"code={textBlocked.Code} err={textBlocked.Error} sets={fake.Calls.Count(c => c.Member == "SetTextContents") - clickOnlySetsBefore} doActions={fake.Calls.Count(c => c.Member == "DoAction") - clickOnlyDoBefore}");
            var clickOnlyAllowed = linuxClickOnly.Dispatch(new ImperiumRequest
            {
                Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true
            });
            Check(clickOnlyAllowed.Ok && fake.Calls.Count(c => c.Member == "DoAction") == clickOnlyDoBefore + 1,
                "DS-7 linux: ClickOnlyApps still permits a click on the same app (DoAction called once)",
                $"ok={clickOnlyAllowed.Ok} code={clickOnlyAllowed.Code} err={clickOnlyAllowed.Error} doActions={fake.Calls.Count(c => c.Member == "DoAction") - clickOnlyDoBefore}");

            // Opt-in confirmation gate parity, proven by the fixture action
            // itself: the SAME resolved dangerous click ("Delete") on the SAME
            // fake AT-SPI tree is classified Confirm by RiskClassifier. With
            // RequireConfirmation=true it must pend and NEVER call DoAction;
            // with RequireConfirmation=false (default) it is downgraded and
            // reaches the downstream executor, which calls DoAction once.
            var panelOn = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), new PolicyConfig { RequireConfirmation = true });
            int onDoBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var onDelete = panelOn.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
            Check(!onDelete.Ok && onDelete.Code == "confirmation_required"
                  && !string.IsNullOrEmpty(onDelete.PendingId) && onDelete.PendingStatus == "pending"
                  && fake.Calls.Count(c => c.Member == "DoAction") == onDoBefore,
                "gate parity(panel-on): resolved 'Delete' click pends with confirmation_required, DoAction never called",
                $"ok={onDelete.Ok} code={onDelete.Code} pending={onDelete.PendingId} doActions={fake.Calls.Count(c => c.Member == "DoAction") - onDoBefore}");

            var panelOff = new LinuxDispatcher(
                () => AtSpiClient.FromTransport(fake), new PolicyConfig { RequireConfirmation = false });
            int offDoBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var offDelete = panelOff.Dispatch(new ImperiumRequest { Command = "click", Name = "Delete", Role = "Button", Semantic = true });
            bool offDeletedAction = offDelete.Data != null && offDelete.Data.TryGetValue("action", out var offAct) && (offAct as string) == "click";
            Check(offDelete.Ok && string.IsNullOrEmpty(offDelete.PendingId) && offDeletedAction
                  && fake.Calls.Count(c => c.Member == "DoAction") == offDoBefore + 1,
                "gate parity(panel-off): same resolved 'Delete' click is downgraded and executes via DoAction once (no pending)",
                $"ok={offDelete.Ok} code={offDelete.Code} pending={offDelete.PendingId} actionOk={offDeletedAction} doActions={fake.Calls.Count(c => c.Member == "DoAction") - offDoBefore}");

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
            int requireDoBefore = fake.Calls.Count(c => c.Member == "DoAction");
            var requireClick = linuxRequire.Dispatch(new ImperiumRequest
            {
                Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true
            });
            Check(!requireClick.Ok && requireClick.Code == "policy_blocked"
                  && requireClick.Error != null && requireClick.Error.Contains("not approved")
                  && string.IsNullOrEmpty(requireClick.PendingId)
                  && fake.Calls.Count(c => c.Member == "DoAction") == requireDoBefore,
                "DS-7 linux: RequireApproval refuses unlisted application, DoAction never called",
                $"code={requireClick.Code} err={requireClick.Error} doActions={fake.Calls.Count(c => c.Member == "DoAction") - requireDoBefore}");
        }

        // ---------- Linux Coder regressions: target resolution / errors ----------
        {
            var desk = BuildFakeDesktop();
            var clean = new LinuxDispatcher(() => AtSpiClient.FromTransport(desk.Fake), new PolicyConfig());

            // A request with NO target criteria must never pick the first
            // actionable element in the tree (same fail-closed rule as id-only).
            // Expected downstream result: the policy gate refuses to act blind
            // (policy_blocked), and no DoAction or pending may result.
            int before = desk.DoActionCount;
            var bare = clean.Dispatch(new ImperiumRequest { Command = "click", Semantic = true });
            Check(!bare.Ok && bare.Code == "policy_blocked"
                  && string.IsNullOrEmpty(bare.PendingId)
                  && desk.DoActionCount == before,
                "LC-1 linux: bare click (no target criteria) fails closed at the policy gate, no DoAction on arbitrary element",
                $"ok={bare.Ok} code={bare.Code} err={bare.Error} doActions={desk.DoActionCount - before}");

            // AutomationId is a real Windows filter; AT-SPI cannot verify it,
            // so a request carrying one must fail closed, never match by name/role
            // while silently dropping the automation_id constraint.
            var aidOnly = clean.Dispatch(new ImperiumRequest { Command = "click", AutomationId = "GoodBtn", Semantic = true });
            Check(!aidOnly.Ok && aidOnly.Code == "policy_blocked"
                  && string.IsNullOrEmpty(aidOnly.PendingId)
                  && desk.DoActionCount == before,
                "LC-1 linux: automation-id-only click fails closed at the policy gate (no AutomationId in AT-SPI), no DoAction",
                $"ok={aidOnly.Ok} code={aidOnly.Code} err={aidOnly.Error} doActions={desk.DoActionCount - before}");

            var aidPlusName = clean.Dispatch(new ImperiumRequest { Command = "click", Name = "GoodBtn", AutomationId = "btn-good", Semantic = true });
            Check(!aidPlusName.Ok && aidPlusName.Code == "policy_blocked"
                  && string.IsNullOrEmpty(aidPlusName.PendingId)
                  && desk.DoActionCount == before,
                "LC-1 linux: name+automation_id click fails closed at the policy gate when automation_id cannot be verified, no DoAction",
                $"ok={aidPlusName.Ok} code={aidPlusName.Code} err={aidPlusName.Error} doActions={desk.DoActionCount - before}");

            // Guard: a real role-only target still resolves and executes.
            var roleOnly = clean.Dispatch(new ImperiumRequest { Command = "click", Role = "Button", Semantic = true });
            Check(roleOnly.Ok && desk.DoActionCount == before + 1,
                "LC-1 linux: role-only click still resolves and executes the first matching actionable Button",
                $"ok={roleOnly.Ok} code={roleOnly.Code} err={roleOnly.Error} doActions={desk.DoActionCount - before}");

            // snapshot --app must filter applications (CLI documents --app NAME).
            var snapAll = clean.Dispatch(new ImperiumRequest { Command = "snapshot" });
            var namesAll = snapAll.Tree?.Select(n => n.Name).ToList() ?? new List<string>();
            Check(snapAll.Ok && namesAll.Contains("GoodBtn") && namesAll.Contains("OtherBtn")
                  && snapAll.NodeCount == snapAll.Tree!.Count,
                "LC-3 linux: unfiltered snapshot returns nodes from both fake applications",
                $"ok={snapAll.Ok} code={snapAll.Code} names={string.Join(",", namesAll)}");

            var snapFiltered = clean.Dispatch(new ImperiumRequest { Command = "snapshot", App = "OtherApp" });
            var namesFiltered = snapFiltered.Tree?.Select(n => n.Name).ToList() ?? new List<string>();
            bool appsOnlyOther = snapFiltered.Data != null
                && snapFiltered.Data.TryGetValue("applications", out var appsObj)
                && appsObj is IEnumerable<string> appsSeq
                && appsSeq.SequenceEqual(new[] { "OtherApp" });
            Check(snapFiltered.Ok && appsOnlyOther
                  && namesFiltered.Contains("OtherBtn") && namesFiltered.Contains("OtherApp")
                  && !namesFiltered.Contains("GoodBtn") && !namesFiltered.Contains("Delete")
                  && snapFiltered.NodeCount == snapFiltered.Tree!.Count,
                "LC-3 linux: snapshot App filter returns only the matching application",
                $"ok={snapFiltered.Ok} code={snapFiltered.Code} names={string.Join(",", namesFiltered)} appsOnlyOther={appsOnlyOther}");

            // SetTextContents returning false must NOT be reported as success.
            int setsBefore = desk.Fake.Calls.Count(c => c.Member == "SetTextContents");
            desk.SetTextResult = true;
            var setTrue = clean.Dispatch(new ImperiumRequest { Command = "set_value", Name = "Search", Text = "hello" });
            bool chars5 = setTrue.Data != null && setTrue.Data.TryGetValue("chars", out var chObj) && chObj is int ch && ch == 5;
            Check(setTrue.Ok && chars5 && desk.Fake.Calls.Count(c => c.Member == "SetTextContents") == setsBefore + 1,
                "LC-2 linux: set_value on verified editable entry calls SetTextContents, true -> Ok",
                $"ok={setTrue.Ok} code={setTrue.Code} err={setTrue.Error} chars5={chars5}");

            desk.SetTextResult = false;
            var setFalse = clean.Dispatch(new ImperiumRequest { Command = "set_value", Name = "Search", Text = "s3cr3t-hello" });
            Check(!setFalse.Ok && setFalse.Code == "action_failed"
                  && (setFalse.Error ?? string.Empty).IndexOf("s3cr3t-hello", StringComparison.Ordinal) < 0,
                "LC-2 linux: SetTextContents returning false is reported as action_failed, never Ok (text not echoed)",
                $"ok={setFalse.Ok} code={setFalse.Code} err={setFalse.Error}");

            // Empty reply (missing boolean out-arg) is NOT a text-write success.
            desk.SetTextResult = null;
            var setEmpty = clean.Dispatch(new ImperiumRequest { Command = "set_value", Name = "Search", Text = "s3cr3t-empty" });
            Check(!setEmpty.Ok && setEmpty.Code == "action_failed"
                  && (setEmpty.Error ?? string.Empty).IndexOf("s3cr3t-empty", StringComparison.Ordinal) < 0,
                "LC-2 linux: SetTextContents empty reply (missing boolean) is action_failed, never Ok (text not echoed)",
                $"ok={setEmpty.Ok} code={setEmpty.Code} err={setEmpty.Error}");
            bool? directEmpty = AtSpiClient.FromTransport(desk.Fake)
                .SetTextContents(FakeDesktop.AppBus, FakeDesktop.EntryPath, "x");
            Check(directEmpty == null,
                "LC-2 linux: AtSpiClient.SetTextContents empty reply surfaces as null (missing reply), not success",
                $"reply={(directEmpty?.ToString() ?? "null")}");
            desk.SetTextResult = true;

            // Nearby equivalent: DoAction with an empty reply used to count as
            // a successful click too; it must fail closed (action_unavailable).
            desk.DoActionResult = null;
            int doBeforeEmpty = desk.DoActionCount;
            var clickEmpty = clean.Dispatch(new ImperiumRequest { Command = "click", Name = "GoodBtn", Role = "Button", Semantic = true });
            Check(!clickEmpty.Ok && clickEmpty.Code == "action_unavailable"
                  && desk.DoActionCount > doBeforeEmpty,
                "LC-2 linux: DoAction empty reply (missing boolean) is action_unavailable, never Ok",
                $"ok={clickEmpty.Ok} code={clickEmpty.Code} err={clickEmpty.Error} doActions={desk.DoActionCount - doBeforeEmpty}");
            desk.DoActionResult = true;
        }

        // Malformed D-Bus data from the transport must surface as an honest
        // atspi_error response from Dispatch, never as an escaping exception.
        {
            var badWire = new AtSpiClient.FakeTransport
            {
                Handler = (bus, path, member) => throw new InvalidDataException("fake malformed D-Bus body")
            };
            var badWireDispatcher = new LinuxDispatcher(() => AtSpiClient.FromTransport(badWire), new PolicyConfig());
            ImperiumResponse badResp;
            try
            {
                badResp = badWireDispatcher.Dispatch(new ImperiumRequest { Command = "snapshot" });
            }
            catch (Exception ex)
            {
                badResp = new ImperiumResponse { Ok = false, Code = "threw:" + ex.GetType().Name };
            }
            Check(!badResp.Ok && badResp.Code == "atspi_error",
                "LC-4 linux: malformed D-Bus data surfaces as atspi_error from Dispatch (no escaping exception)",
                $"code={badResp.Code} err={badResp.Error}");
        }

        // ---------- Linux Coder regressions: CLI argument validation ----------
        {
            string? U(string[] a) { _ = LinuxCli.Parse(a, out var err, out _); return err; }

            Check(U(new[] { "snapshot", "--bogus" }) is string e1 && e1.Contains("--bogus"),
                "LC-5 cli: unknown option is a usage error (was silently ignored)", U(new[] { "snapshot", "--bogus" }) ?? "(null)");
            Check(U(new[] { "snapshot", "--max-nodes", "abc" }) != null,
                "LC-5 cli: non-numeric --max-nodes is a usage error (was silently ignored)", U(new[] { "snapshot", "--max-nodes", "abc" }) ?? "(null)");
            Check(U(new[] { "snapshot", "--max-nodes", "0" }) != null && U(new[] { "snapshot", "--max-nodes", "-5" }) != null,
                "LC-5 cli: non-positive --max-nodes is a usage error", U(new[] { "snapshot", "--max-nodes", "0" }) ?? "(null)");
            Check(U(new[] { "snapshot", "--max-nodes" }) != null,
                "LC-5 cli: --max-nodes without a value is a usage error", U(new[] { "snapshot", "--max-nodes" }) ?? "(null)");
            Check(U(new[] { "click", "--name" }) != null,
                "LC-5 cli: click --name without a value is a usage error", U(new[] { "click", "--name" }) ?? "(null)");
            Check(U(new[] { "snapshot", "--name", "Foo" }) != null,
                "LC-5 cli: option not consumed by snapshot (--name) is a usage error, not silently dropped", U(new[] { "snapshot", "--name", "Foo" }) ?? "(null)");
            Check(U(new[] { "set-value", "--name", "Search", "--text", "hi", "--role", "Edit" }) != null,
                "LC-5 cli: option not consumed by set-value (--role) is a usage error", U(new[] { "set-value", "--name", "Search", "--text", "hi", "--role", "Edit" }) ?? "(null)");
            Check(U(new[] { "click", "--name", "GoodBtn", "--app", "Notes" }) != null,
                "LC-5 cli: option not consumed by click (--app) is a usage error", U(new[] { "click", "--name", "GoodBtn", "--app", "Notes" }) ?? "(null)");

            var snapReq = LinuxCli.Parse(new[] { "snapshot", "--app", "Notes", "--max-nodes", "10" }, out var snapErr, out var snapHelp);
            Check(snapErr == null && !snapHelp && snapReq.Command == "snapshot" && snapReq.App == "Notes" && snapReq.MaxNodes == 10,
                "LC-5 cli: snapshot --app Notes --max-nodes 10 parses", $"err={snapErr} cmd={snapReq.Command} app={snapReq.App} max={snapReq.MaxNodes}");

            var clickReq = LinuxCli.Parse(new[] { "click", "--role", "Button" }, out var clickErr, out _);
            Check(clickErr == null && clickReq.Command == "click" && clickReq.Role == "Button"
                  && string.IsNullOrEmpty(clickReq.Name) && clickReq.Semantic == true,
                "LC-5 cli: click --role Button (role-only target) parses", $"err={clickErr} cmd={clickReq.Command} role={clickReq.Role} semantic={clickReq.Semantic}");

            var setReq = LinuxCli.Parse(new[] { "set-value", "--name", "Search", "--text", "hello" }, out var setErr, out _);
            Check(setErr == null && setReq.Command == "set_value" && setReq.Name == "Search"
                  && setReq.Text == "hello" && setReq.Role == null,
                "LC-5 cli: set-value --name Search --text hello parses", $"err={setErr} cmd={setReq.Command} name={setReq.Name}");

            var shutReq = LinuxCli.Parse(new[] { "shutdown" }, out var shutErr, out _);
            Check(shutErr == null && shutReq.Command == "shutdown",
                "LC-5 cli: registered-but-unimplemented command passes through to the gate", $"err={shutErr} cmd={shutReq.Command}");

            _ = LinuxCli.Parse(new[] { "status", "--help" }, out var helpErr, out var helpFlag);
            var helpReq = LinuxCli.Parse(new[] { "--help" }, out var helpErr2, out var helpFlag2);
            Check(helpFlag && helpErr == null && helpFlag2 && helpErr2 == null,
                "LC-5 cli: --help is not a usage error (exits cleanly with usage text)", $"err={helpErr} help={helpFlag}");

            var emptyReq = LinuxCli.Parse(Array.Empty<string>(), out var emptyErr, out _);
            Check(emptyErr != null && emptyReq.Command == string.Empty,
                "LC-5 cli: empty command line is a usage error", emptyErr ?? "(null)");
        }

        // ---------- Linux Coder regressions: CLI option values are not swallowed ----------
        {
            string? U(string[] a) { _ = LinuxCli.Parse(a, out var err, out _); return err; }

            // Next() used to consume the following option as the value.
            var e1 = U(new[] { "snapshot", "--app", "--max-nodes" });
            Check(e1 != null && e1.Contains("--app") && e1.Contains("butuh nilai"),
                "LC-11 cli: 'snapshot --app --max-nodes' reports missing value for --app (was silently App='--max-nodes')",
                e1 ?? "(null)");
            var e2 = U(new[] { "click", "--name", "--role" });
            Check(e2 != null && e2.Contains("--name") && e2.Contains("butuh nilai"),
                "LC-11 cli: 'click --name --role' reports missing value for --name (was silently Name='--role')",
                e2 ?? "(null)");
            var e3 = U(new[] { "snapshot", "--app", "--max-nodes", "10" });
            Check(e3 != null && e3.Contains("--app") && !e3.Contains("tidak dikenal"),
                "LC-11 cli: 'snapshot --app --max-nodes 10' reports missing value for --app without blaming/consuming --max-nodes",
                e3 ?? "(null)");
            var e4 = U(new[] { "set-value", "--name", "Search", "--text", "--role" });
            Check(e4 != null && e4.Contains("--text") && e4.Contains("butuh nilai"),
                "LC-11 cli: 'set-value --name Search --text --role' reports missing value for --text (was silently Text='--role')",
                e4 ?? "(null)");
            var e5 = U(new[] { "set-value", "--name", "--text", "hello" });
            Check(e5 != null && e5.Contains("--name") && !e5.Contains("tidak dikenal"),
                "LC-11 cli: 'set-value --name --text hello' reports missing value for --name without consuming --text",
                e5 ?? "(null)");
            var e6 = U(new[] { "snapshot", "--max-nodes", "--app", "Notes" });
            Check(e6 != null && e6.Contains("--max-nodes") && e6.Contains("butuh nilai"),
                "LC-11 cli: 'snapshot --max-nodes --app Notes' reports missing value for --max-nodes (was numeric error for '--app')",
                e6 ?? "(null)");
            var e7 = U(new[] { "click", "--name", "GoodBtn", "--role" });
            Check(e7 != null && e7.Contains("--role") && e7.Contains("butuh nilai"),
                "LC-11 cli: trailing '--role' without value is still a usage error",
                e7 ?? "(null)");
            var e8 = U(new[] { "snapshot", "--bogus", "10" });
            Check(e8 != null && e8.Contains("--bogus"),
                "LC-11 cli: unknown option followed by a bare token still reports the unknown option",
                e8 ?? "(null)");

            // Values that begin with '-' remain expressible via --option=value.
            var inlineText = LinuxCli.Parse(new[] { "set-value", "--name", "Search", "--text=--role" }, out var inErr1, out _);
            Check(inErr1 == null && inlineText.Command == "set_value" && inlineText.Name == "Search" && inlineText.Text == "--role",
                "LC-11 cli: --text=--role passes a dash-leading value literally (inline form)",
                $"err={inErr1} text={inlineText.Text}");
            var inlineSnap = LinuxCli.Parse(new[] { "snapshot", "--app=Notes", "--max-nodes=12" }, out var inErr2, out _);
            Check(inErr2 == null && inlineSnap.Command == "snapshot" && inlineSnap.App == "Notes" && inlineSnap.MaxNodes == 12,
                "LC-11 cli: --app=Notes --max-nodes=12 inline values parse",
                $"err={inErr2} app={inlineSnap.App} max={inlineSnap.MaxNodes}");
            var inErr3 = U(new[] { "set-value", "--name=Search", "--text=-5" });
            Check(inErr3 == null, "LC-11 cli: --text=-5 (negative literal text) is accepted via inline form", inErr3 ?? "(null)");
            var e9 = U(new[] { "snapshot", "--max-nodes=-5" });
            Check(e9 != null && e9.Contains("positif"),
                "LC-11 cli: --max-nodes=-5 is still rejected as non-positive", e9 ?? "(null)");
            var e10 = U(new[] { "click", "--name=GoodBtn", "--role=Button", "--bogus=x" });
            Check(e10 != null && e10.Contains("--bogus"),
                "LC-11 cli: unknown inline option --bogus=x is reported as unknown option", e10 ?? "(null)");

            // The short help flag "-h" is an option too: it must not be
            // swallowed as a value; it triggers help (cleanly) instead, and
            // can still be passed literally inline.
            var dashHReq = LinuxCli.Parse(new[] { "click", "--name", "-h" }, out var dashHErr, out var dashHHelp);
            Check(dashHHelp && string.IsNullOrEmpty(dashHReq.Name) && string.IsNullOrEmpty(dashHReq.Command),
                "LC-11 cli: 'click --name -h' shows help instead of silently setting Name='-h'",
                $"err={dashHErr} help={dashHHelp} name={dashHReq.Name} cmd={dashHReq.Command}");
            var inlineDashH = LinuxCli.Parse(new[] { "click", "--name=-h" }, out var inErr4, out _);
            Check(inErr4 == null && inlineDashH.Command == "click" && inlineDashH.Name == "-h",
                "LC-11 cli: --name=-h passes the literal '-h' via inline form",
                $"err={inErr4} name={inlineDashH.Name}");
            // Ordinary words like "help" remain valid element names/targets.
            var helpNameReq = LinuxCli.Parse(new[] { "click", "--name", "help" }, out var helpNameErr, out var helpNameFlag);
            Check(helpNameErr == null && !helpNameFlag && helpNameReq.Name == "help",
                "LC-11 cli: 'click --name help' targets an element named help (not the help flag)",
                $"err={helpNameErr} flag={helpNameFlag} name={helpNameReq.Name}");
        }

        // ---------- Linux Coder regressions: signed 16-bit D-Bus 'n' decode ----------
        // Hand-built little-endian wire bytes. D-Bus INT16 ('n') is 2 bytes,
        // 2-byte aligned, two's complement; the old reader used ReadInt32
        // (4-byte aligned, 4 bytes) and corrupted every following value.
        {
            DbusConnection.DbusValue[]? Try(string sig, byte[] body, out string err)
            {
                err = "";
                try { return DbusConnection.DecodeBody(body, sig).ToArray(); }
                catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; return null; }
            }

            var pos = Try("n", new byte[] { 0xFF, 0x7F }, out var pe); // 32767
            Check(pos != null && pos.Length == 1 && pos[0].Signature == "n"
                  && pos[0].Value is short sh && sh == short.MaxValue,
                "LC-10 dbus: int16 'n' positive extreme 32767 decodes as short from 2 wire bytes",
                $"err={pe} val={pos?[0].Value ?? "(null)"} type={pos?[0].Value?.GetType().Name ?? "(null)"}");

            var neg = Try("n", new byte[] { 0x00, 0x80 }, out var ne); // -32768
            Check(neg != null && neg.Length == 1 && neg[0].Value is short sn && sn == short.MinValue,
                "LC-10 dbus: int16 'n' negative extreme -32768 decodes as short -32768 (two's complement, not zero-extended)",
                $"err={ne} val={neg?[0].Value ?? "(null)"}");

            // "nq": n=-32768 at 0..2, q=65535 at 2..4 (both 2-aligned, no padding).
            var nq = Try("nq", new byte[] { 0x00, 0x80, 0xFF, 0xFF }, out var nqe);
            Check(nq != null && nq.Length == 2
                  && nq[0].Value is short qn && qn == short.MinValue
                  && nq[1].Signature == "q" && nq[1].Value is ushort qu && qu == ushort.MaxValue,
                "LC-10 dbus: 'nq' reads int16 -32768 then uint16 65535 at offset 2 (no 4-byte alignment gap)",
                $"err={nqe} n={nq?[0].Value ?? "(null)"} q={nq?[1].Value ?? "(null)"}");

            // "yniq": y at 0, 1 pad byte, n=-2 at 2..4, i=-2147483648 at 4..8,
            // q=0xBEEF at 8..10 -> proves alignment with byte before and 32-bit/16-bit neighbors after.
            var mix = Try("yniq", new byte[] { 0xAB, 0x00, 0xFE, 0xFF, 0x00, 0x00, 0x00, 0x80, 0xEF, 0xBE }, out var mxe);
            Check(mix != null && mix.Length == 4
                  && mix[0].Value is byte my && my == 0xAB
                  && mix[1].Value is short mn && mn == -2
                  && mix[2].Value is int mi && mi == int.MinValue
                  && mix[3].Value is ushort mq && mq == 0xBEEF,
                "LC-10 dbus: 'yniq' int16 -2 sits at offset 2 after byte+pad, then int32 and uint16 neighbors decode aligned",
                $"err={mxe} vals={(mix == null ? "(null)" : string.Join(",", mix.Select(v => v.Value)))}");

            // "an": array length 4 at 0..4, elements at 4..8: [-32768, 32767].
            var arr = Try("an", new byte[] { 0x04, 0x00, 0x00, 0x00, 0x00, 0x80, 0xFF, 0x7F }, out var ae);
            var arrItems = arr != null && arr.Length == 1 ? arr[0].AsArray()?.ToArray() : null;
            Check(arrItems != null && arrItems.Length == 2
                  && arrItems[0].Value is short a0 && a0 == short.MinValue
                  && arrItems[1].Value is short a1 && a1 == short.MaxValue,
                "LC-10 dbus: array of int16 'an' decodes both elements [-32768, 32767] (old reader consumed 4 bytes each and returned 1)",
                $"err={ae} count={arrItems?.Length} vals={(arrItems == null ? "(null)" : string.Join(",", arrItems.Select(v => v.Value)))}");

            // "(yn)": struct aligned 8, y at 0, pad, n=-32768 at 2..4.
            var st = Try("(yn)", new byte[] { 0x07, 0x00, 0x00, 0x80 }, out var se);
            var stFields = st != null && st.Length == 1 ? st[0].AsStruct() : null;
            Check(stFields != null && stFields.Count == 2
                  && stFields[0].Value is byte sy && sy == 7
                  && stFields[1].Value is short s16 && s16 == short.MinValue,
                "LC-10 dbus: struct '(yn)' int16 field -32768 decodes 2-byte aligned inside the struct",
                $"err={se} vals={(stFields == null ? "(null)" : string.Join(",", stFields.Select(v => v.Value)))}");

            // "v" carrying variant signature 'n': sig at 0..3, pad byte at 3,
            // contained int16 at 4..6 => 32767. (Body signature is just "v";
            // the contained type comes from the variant signature on the wire.)
            var vn = Try("v", new byte[] { 1, (byte)'n', 0, 0, 0xFF, 0x7F }, out var ve);
            Check(vn != null && vn.Length == 1 && vn[0].AsInt16() == 32767,
                "LC-10 dbus: variant carrying int16 (signature 'n') decodes to 32767",
                $"err={ve} val={vn?[0].Value ?? "(null)"}");

            // Encode side: BodyWriter must write int16/uint16 as 2-byte,
            // 2-byte-aligned little-endian with the same sign handling.
            byte[] enc = Array.Empty<byte>();
            string encErr = "";
            try { enc = DbusConnection.EncodeBody(DbusConnection.DbusValue.FromInt16(short.MinValue), DbusConnection.DbusValue.FromInt16(short.MaxValue), DbusConnection.DbusValue.FromUInt16(ushort.MaxValue)); }
            catch (Exception ex) { encErr = ex.GetType().Name + ": " + ex.Message; }
            Check(encErr == "" && enc.SequenceEqual(new byte[] { 0x00, 0x80, 0xFF, 0x7F, 0xFF, 0xFF }),
                "LC-10 dbus: EncodeBody int16/uint16 writes LE 2-byte aligned bytes (min/max extremes)",
                $"err={encErr} bytes={BitConverter.ToString(enc)}");

            var encDec = Try("nnq", enc, out var nde);
            Check(encDec != null && encDec.Length == 3
                  && encDec[0].AsInt16() == short.MinValue && encDec[1].AsInt16() == short.MaxValue
                  && encDec[2].AsUInt16() == ushort.MaxValue,
                "LC-10 dbus: encoded int16/uint16 body round-trips through DecodeBody ('nnq')",
                $"err={nde} vals={(encDec == null ? "(null)" : string.Join(",", encDec.Select(v => v.Value)))}");

            // Neighboring alignment on the encode side: n=-2 at 0..2, pad 2..4, i=int.MinValue at 4..8.
            byte[] encMix = Array.Empty<byte>();
            string encMixErr = "";
            try { encMix = DbusConnection.EncodeBody(DbusConnection.DbusValue.FromInt16(-2), DbusConnection.DbusValue.FromInt32(int.MinValue)); }
            catch (Exception ex) { encMixErr = ex.GetType().Name + ": " + ex.Message; }
            Check(encMixErr == "" && encMix.SequenceEqual(new byte[] { 0xFE, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80 }),
                "LC-10 dbus: EncodeBody aligns int32 after a leading int16 (2 pad bytes inserted)",
                $"err={encMixErr} bytes={BitConverter.ToString(encMix)}");
        }

        // ---------- Linux Coder regressions: D-Bus body codec alignment/bounds ----------
        // Hand-built little-endian D-Bus bodies (independent of production writer):
        // dict entries are 8-byte aligned structs; variants are 1-byte aligned.
        {
            // a{ss}: array length at 0..4, 4 pad bytes, two entries at 8 and 24.
            var b = new List<byte>();
            void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
            void Pad(int align) { while (b.Count % align != 0) b.Add(0); }
            void Str(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                U32((uint)bytes.Length); b.AddRange(bytes); b.Add(0);
            }
            U32(0);          // length placeholder
            Pad(8);          // 4 pad bytes: first dict entry MUST start at offset 8
            Str("k1"); Pad(4); Str("v1");
            Pad(8);
            Str("k2"); Pad(4); Str("v2");
            var body1 = b.ToArray();
            BitConverter.GetBytes((uint)(body1.Length - 8)).CopyTo(body1, 0);
            DbusConnection.DbusValue[]? arr1 = null;
            string err1 = "";
            try { arr1 = DbusConnection.DecodeBody(body1, "a{ss}") is { Count: 1 } r ? r[0].AsArray()?.ToArray() : null; }
            catch (Exception ex) { err1 = ex.GetType().Name + ": " + ex.Message; }
            bool ok1 = arr1 != null && arr1.Length == 2
                && arr1[0].AsStruct() is { Count: 2 } e0 && e0[0].AsString() == "k1" && e0[1].AsString() == "v1"
                && arr1[1].AsStruct() is { Count: 2 } e1 && e1[0].AsString() == "k2" && e1[1].AsString() == "v2";
            Check(ok1, "LC-6 dbus: a{ss} dict entries decode with 8-byte alignment (pad before first entry)",
                $"err={err1} keys={(arr1 == null ? "(null)" : string.Join(",", arr1.Select(x => x.AsStruct()?[0].AsString())))}");
        }
        {
            // a{sv}: key "k" -> variant('s') "val"; entry at offset 8.
            var b = new List<byte>();
            void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
            void Pad(int align) { while (b.Count % align != 0) b.Add(0); }
            void Str(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                U32((uint)bytes.Length); b.AddRange(bytes); b.Add(0);
            }
            U32(0);
            Pad(8);
            Str("k"); // 8..14; the value is a VARIANT, whose signature is 1-aligned
            b.Add(1); b.Add((byte)'s'); b.Add(0); // variant signature 's' at 14..17
            Pad(4);
            Str("val");
            var body = b.ToArray();
            BitConverter.GetBytes((uint)(body.Length - 8)).CopyTo(body, 0);
            DbusConnection.DbusValue[]? arr = null;
            string err = "";
            try { arr = DbusConnection.DecodeBody(body, "a{sv}") is { Count: 1 } r ? r[0].AsArray()?.ToArray() : null; }
            catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
            var entry = arr != null && arr.Length == 1 ? arr[0].AsStruct() : null;
            bool ok = entry != null && entry.Count == 2 && entry[0].AsString() == "k" && entry[1].AsString() == "val";
            Check(ok, "LC-6 dbus: a{sv} dict entry decodes key and unwraps variant string value",
                $"err={err} val={entry?[1].AsString() ?? "(null)"}");
        }
        {
            // av: two variants, first holds string "a" (ends at offset 14, not
            // 4-aligned), second MUST start immediately at 14 (variants align 1).
            var b = new List<byte>();
            void U32(uint v) => b.AddRange(BitConverter.GetBytes(v));
            void Pad(int align) { while (b.Count % align != 0) b.Add(0); }
            void Str(string s)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                U32((uint)bytes.Length); b.AddRange(bytes); b.Add(0);
            }
            U32(0); // 0..4
            b.Add(1); b.Add((byte)'s'); b.Add(0); // variant 1 signature at 4..7
            Pad(4); Str("a");                     // value at 8..14
            b.Add(1); b.Add((byte)'s'); b.Add(0); // variant 2 signature at 14..17
            Pad(4); Str("b");                     // value at 20..26
            var body = b.ToArray();
            BitConverter.GetBytes((uint)(body.Length - 4)).CopyTo(body, 0);
            DbusConnection.DbusValue[]? arr = null;
            string err = "";
            try { arr = DbusConnection.DecodeBody(body, "av") is { Count: 1 } r ? r[0].AsArray()?.ToArray() : null; }
            catch (Exception ex) { err = ex.GetType().Name + ": " + ex.Message; }
            bool ok = arr != null && arr.Length == 2 && arr[0].AsString() == "a" && arr[1].AsString() == "b";
            Check(ok, "LC-6 dbus: av variant array elements align to 1 (no bogus 4-byte padding between variants)",
                $"err={err} vals={(arr == null ? "(null)" : string.Join(",", arr.Select(x => x.AsString())))}");
        }
        {
            bool OverflowArrayRejected()
            {
                try { DbusConnection.DecodeBody(BitConverter.GetBytes(0x7FFFFFFFu), "a{ss}"); return false; }
                catch (InvalidDataException) { return true; }
                catch { return false; }
            }
            bool HugeStringRejected()
            {
                try { DbusConnection.DecodeBody(BitConverter.GetBytes(0xFFFFFFFFu), "s"); return false; }
                catch (InvalidDataException) { return true; }
                catch { return false; }
            }
            bool MissingNulRejected()
            {
                var body = new List<byte>();
                body.AddRange(BitConverter.GetBytes(1u)); body.Add((byte)'a'); // no NUL terminator
                try { DbusConnection.DecodeBody(body.ToArray(), "s"); return false; }
                catch (InvalidDataException) { return true; }
                catch { return false; }
            }
            Check(OverflowArrayRejected(), "LC-6 dbus: array length exceeding body bounds throws InvalidDataException", "not rejected as InvalidDataException");
            Check(HugeStringRejected(), "LC-6 dbus: 0xFFFFFFFF string length throws InvalidDataException (no ArgumentOutOfRange)", "not rejected as InvalidDataException");
            Check(MissingNulRejected(), "LC-6 dbus: string missing NUL terminator throws InvalidDataException", "accepted without NUL");
        }
        {
            // Byte-order byte: D-Bus spec uses 'l' (little-endian) or 'B'
            // (big-endian). This codec only decodes little-endian, so a 'B'
            // or bogus 'L' message must be rejected, never misdecoded as LE.
            bool Rejects(byte orderByte)
            {
                var big = BuildExampleReply();
                big[0] = orderByte;
                try { DbusConnection.DecodeMessage(big); return false; }
                catch (InvalidDataException) { return true; }
                catch { return false; }
            }
            Check(Rejects((byte)'B') && Rejects((byte)'L') && Rejects((byte)'x'),
                "LC-6 dbus: DecodeMessage rejects big-endian 'B' and invalid 'L' byte-order markers",
                $"B={Rejects((byte)'B')} L={Rejects((byte)'L')} x={Rejects((byte)'x')}");
        }

        // ---------- Linux Coder regressions: empty action name index alignment ----------
        {
            var fake = new AtSpiClient.FakeTransport();
            const string appBus = ":1.7", appPath = "/org/a11y/atspi/accessible/app7";
            const string menuPath = "/org/a11y/atspi/accessible/app7/menu";
            DbusConnection.DbusValue S(string v) => DbusConnection.DbusValue.FromString(v);
            DbusConnection.DbusValue U(uint v) => DbusConnection.DbusValue.FromUInt32(v);
            DbusConnection.DbusValue Arr(params DbusConnection.DbusValue[] items) => new() { Signature = "av", Value = items };
            DbusConnection.DbusValue Ref(string b, string p) =>
                new() { Signature = "(so)", Value = new List<DbusConnection.DbusValue> { S(b), S(p) } };
            var invokedIndexes = new List<int>();
            DbusConnection.DbusValue[] NamesFor(DbusConnection.DbusValue[] a) => a.Length == 1
                ? a[0].AsInt32() switch
                {
                    0 => new[] { S("") },     // wire action 0 has an empty name
                    1 => new[] { S("press") }, // wire action 1
                    _ => new[] { S("click") }  // wire action 2
                }
                : Array.Empty<DbusConnection.DbusValue>();
            fake.HandlerWithArgs = (bus, path, member, args) => member switch
            {
                "Get" when path == appPath => new[] { S("ActionsApp") },
                "Get" when path == menuPath => new[] { S("MenuBtn") },
                "GetRoleName" when path == appPath => new[] { S("application") },
                "GetRoleName" when path == menuPath => new[] { S("push button") },
                "GetRole" when path == appPath => new[] { U(75) },
                "GetRole" when path == menuPath => new[] { U(43) },
                "GetState" => new[] { Arr(U(23), U(24), U(11)) },
                "GetInterfaces" when path == menuPath => new[] { Arr(S("org.a11y.atspi.Action")) },
                "GetInterfaces" => new[] { Arr() },
                "GetChildren" when path == AtSpiClient.DesktopRootObjectPath => new[] { Arr(Ref(appBus, appPath)) },
                "GetChildren" when path == appPath => new[] { Arr(Ref(appBus, menuPath)) },
                "GetChildren" => new[] { Arr() },
                "GetNActions" when path == menuPath => new[] { DbusConnection.DbusValue.FromInt32(3) },
                "GetActionName" when path == menuPath => NamesFor(args),
                "DoAction" when path == menuPath => RecordDoAction(args),
                _ => Array.Empty<DbusConnection.DbusValue>()
            };
            DbusConnection.DbusValue[] RecordDoAction(DbusConnection.DbusValue[] a)
            {
                invokedIndexes.Add(a.Length > 0 ? a[0].AsInt32() : -1);
                return new[] { new DbusConnection.DbusValue { Signature = "b", Value = true } };
            }
            var disp = new LinuxDispatcher(() => AtSpiClient.FromTransport(fake), new PolicyConfig());
            var resp = disp.Dispatch(new ImperiumRequest { Command = "click", Name = "MenuBtn", Role = "Button", Semantic = true });
            bool actionNameOk = resp.Data != null && resp.Data.TryGetValue("action", out var actObj) && (actObj as string) == "click";
            Check(resp.Ok && actionNameOk && invokedIndexes.SequenceEqual(new[] { 2 }),
                "LC-7 linux: empty GetActionName(0) keeps wire indices aligned (click is action 2, not 1/press)",
                $"ok={resp.Ok} code={resp.Code} err={resp.Error} invoked=[{string.Join(",", invokedIndexes)}] actionOk={actionNameOk}");
        }

        // ---------- Linux Coder regressions: vanished child mid-snapshot ----------
        {
            var fake = new AtSpiClient.FakeTransport();
            const string appBus = ":1.8", appPath = "/org/a11y/atspi/accessible/app8";
            const string goodPath = "/org/a11y/atspi/accessible/app8/good";
            const string fragilePath = "/org/a11y/atspi/accessible/app8/fragile";
            DbusConnection.DbusValue S(string v) => DbusConnection.DbusValue.FromString(v);
            DbusConnection.DbusValue U(uint v) => DbusConnection.DbusValue.FromUInt32(v);
            DbusConnection.DbusValue Arr(params DbusConnection.DbusValue[] items) => new() { Signature = "av", Value = items };
            DbusConnection.DbusValue Ref(string b, string p) =>
                new() { Signature = "(so)", Value = new List<DbusConnection.DbusValue> { S(b), S(p) } };
            fake.Handler = (bus, path, member) => member switch
            {
                "GetChildren" when path == fragilePath =>
                    throw new DbusConnection.DbusErrorException("org.freedesktop.DBus.Error.UnknownObject", "node vanished"),
                "Get" when path == appPath => new[] { S("FragileApp") },
                "Get" when path == goodPath => new[] { S("GoodBtn") },
                "Get" when path == fragilePath => new[] { S("Fragile") },
                "GetRoleName" when path == appPath => new[] { S("application") },
                "GetRoleName" => new[] { S("push button") },
                "GetRole" when path == appPath => new[] { U(75) },
                "GetRole" => new[] { U(43) },
                "GetState" => new[] { Arr(U(23), U(24), U(11)) },
                "GetInterfaces" => new[] { Arr(S("org.a11y.atspi.Action")) },
                "GetChildren" when path == AtSpiClient.DesktopRootObjectPath => new[] { Arr(Ref(appBus, appPath)) },
                "GetChildren" when path == appPath => new[] { Arr(Ref(appBus, goodPath), Ref(appBus, fragilePath)) },
                "GetChildren" => new[] { Arr() },
                _ => Array.Empty<DbusConnection.DbusValue>()
            };
            var disp = new LinuxDispatcher(() => AtSpiClient.FromTransport(fake), new PolicyConfig());
            ImperiumResponse resp;
            try { resp = disp.Dispatch(new ImperiumRequest { Command = "snapshot" }); }
            catch (Exception ex) { resp = new ImperiumResponse { Ok = false, Code = "threw:" + ex.GetType().Name }; }
            var names = resp.Tree?.Select(n => n.Name).ToList() ?? new List<string>();
            Check(resp.Ok && names.Contains("GoodBtn") && names.Contains("Fragile"),
                "LC-8 linux: a child that vanishes mid-walk (GetChildren DbusError) is skipped; rest of snapshot survives",
                $"ok={resp.Ok} code={resp.Code} err={resp.Error} names={string.Join(",", names)}");
        }

        // ---------- Linux Coder regressions: DbusConnection over loopback socket ----------
        {
            const string HelloReplyName = ":1.9";

            // 9a: a signal (reply_serial 0) with a body is skipped and its
            // body consumed before the real reply; the next call still works.
            using (var server = new FakeDbusServer())
            {
                uint srv = 500;
                server.Handler = (hdr, raw, send) =>
                {
                    if (DbusTestFrames.Member(hdr) == "Hello")
                    {
                        send(DbusTestFrames.Reply(hdr.Serial, ++srv, "s", DbusTestFrames.StringBody(HelloReplyName)));
                        return;
                    }
                    send(DbusTestFrames.Signal(++srv, "s", DbusTestFrames.StringBody("signal-body-must-be-consumed")));
                    send(DbusTestFrames.Reply(hdr.Serial, ++srv, "s", DbusTestFrames.StringBody("pong:" + DbusTestFrames.Member(hdr))));
                };
                const string name = "LC-9 dbus socket: signal with body before reply is skipped, reply decoded, next call stays aligned";
                try
                {
                    using var conn = DbusConnection.ConnectTcp("127.0.0.1", server.Port, TimeSpan.FromSeconds(3));
                    var r1 = conn.Call("dest.A", "/obj", "iface.A", "Echo", new[] { DbusConnection.DbusValue.FromString("ping") }, "s", TimeSpan.FromSeconds(2));
                    var r2 = conn.Call("dest.A", "/obj", "iface.A", "Echo2", new[] { DbusConnection.DbusValue.FromString("ping2") }, "s", TimeSpan.FromSeconds(2));
                    string a = r1.Count == 1 ? r1[0].AsString() ?? "(null)" : "(none)";
                    string b = r2.Count == 1 ? r2[0].AsString() ?? "(null)" : "(none)";
                    Check(a == "pong:Echo" && b == "pong:Echo2", name, $"r1={a} r2={b}");
                }
                catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
            }

            // 9b: an Error reply surfaces as DbusErrorException with its name/message.
            using (var server = new FakeDbusServer())
            {
                uint srv = 600;
                server.Handler = (hdr, raw, send) =>
                {
                    if (DbusTestFrames.Member(hdr) == "Hello")
                    {
                        send(DbusTestFrames.Reply(hdr.Serial, ++srv, "s", DbusTestFrames.StringBody(HelloReplyName)));
                        return;
                    }
                    send(DbusTestFrames.Error(hdr.Serial, ++srv, "org.freedesktop.DBus.Error.UnknownMethod", "no such method here"));
                };
                const string name = "LC-9 dbus socket: error reply raises DbusErrorException with error name and message";
                try
                {
                    using var conn = DbusConnection.ConnectTcp("127.0.0.1", server.Port, TimeSpan.FromSeconds(3));
                    try
                    {
                        _ = conn.Call("dest.A", "/obj", "iface.A", "Missing", null, null, TimeSpan.FromSeconds(2));
                        Check(false, name, "call succeeded unexpectedly");
                    }
                    catch (DbusConnection.DbusErrorException ex)
                    {
                        Check(ex.ErrorName == "org.freedesktop.DBus.Error.UnknownMethod" && ex.Message == "no such method here",
                            name, $"name={ex.ErrorName} msg={ex.Message}");
                    }
                }
                catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
            }

            // 9c: concurrent callers. The server delays the reply to the FIRST
            // request it receives (350 ms) and replies to any later request
            // immediately. Without serializing the whole exchange, caller A
            // reads and discards caller B's reply and B times out.
            using (var server = new FakeDbusServer())
            {
                uint srv = 700;
                int nonHello = 0;
                server.Handler = (hdr, raw, send) =>
                {
                    if (DbusTestFrames.Member(hdr) == "Hello")
                    {
                        send(DbusTestFrames.Reply(hdr.Serial, ++srv, "s", DbusTestFrames.StringBody(HelloReplyName)));
                        return;
                    }
                    int bodyStart = (16 + (int)hdr.HeaderLength + 7) & ~7;
                    var body = raw.AsSpan(bodyStart, raw.Length - bodyStart).ToArray();
                    string arg = DbusConnection.DecodeBody(body, hdr.Signature ?? string.Empty)[0].AsString() ?? "";
                    var reply = DbusTestFrames.Reply(hdr.Serial, Interlocked.Increment(ref srv), "s", DbusTestFrames.StringBody("reply:" + arg));
                    if (Interlocked.Increment(ref nonHello) == 1)
                        _ = Task.Run(async () => { await Task.Delay(350); send(reply); });
                    else
                        send(reply);
                };
                const string name = "LC-9 dbus socket: concurrent callers each receive their own reply (no reply theft, delayed first reply)";
                try
                {
                    using var conn = DbusConnection.ConnectTcp("127.0.0.1", server.Port, TimeSpan.FromSeconds(3));
                    using var gate = new ManualResetEventSlim(false);
                    string Run(string arg)
                    {
                        gate.Wait();
                        try
                        {
                            var r = conn.Call("dest.A", "/obj", "iface.A", "Echo",
                                new[] { DbusConnection.DbusValue.FromString(arg) }, "s", TimeSpan.FromSeconds(2));
                            return r.Count > 0 ? r[0].AsString() ?? "(null)" : "(empty)";
                        }
                        catch (Exception ex) { return "EX:" + ex.GetType().Name; }
                    }
                    var t1 = Task.Run(() => Run("first"));
                    var t2 = Task.Run(() => Run("second"));
                    gate.Set();
                    bool done = Task.WaitAll(new[] { t1, t2 }, 6000);
                    string a = done ? t1.Result : "(wait-timeout)";
                    string b = done ? t2.Result : "(wait-timeout)";
                    bool ok = done && ((a == "reply:first" && b == "reply:second") || (a == "reply:second" && b == "reply:first"));
                    Check(ok, name, $"task1->{a} task2->{b}");
                }
                catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
            }

            // 9d: malformed wire frames from the bus are rejected with
            // InvalidDataException: huge header length, and big-endian 'B'.
            using (var server = new FakeDbusServer())
            {
                const string name = "LC-9 dbus socket: reply with huge header length raises InvalidDataException (no huge allocation)";
                server.Handler = (hdr, raw, send) =>
                {
                    if (DbusTestFrames.Member(hdr) == "Hello")
                    {
                        send(DbusTestFrames.Reply(hdr.Serial, 900, "s", DbusTestFrames.StringBody(HelloReplyName)));
                        return;
                    }
                    var bogus = new byte[16];
                    bogus[0] = (byte)'l'; bogus[1] = 2; bogus[2] = 0; bogus[3] = 1;
                    BitConverter.GetBytes(0u).CopyTo(bogus, 4);             // body_len
                    BitConverter.GetBytes(901u).CopyTo(bogus, 8);           // serial
                    BitConverter.GetBytes(0xFFFFFFF0u).CopyTo(bogus, 12);   // header_len (absurd)
                    send(bogus);
                };
                try
                {
                    using var conn = DbusConnection.ConnectTcp("127.0.0.1", server.Port, TimeSpan.FromSeconds(3));
                    try
                    {
                        _ = conn.Call("dest.A", "/obj", "iface.A", "Echo", null, null, TimeSpan.FromSeconds(2));
                        Check(false, name, "call succeeded unexpectedly");
                    }
                    catch (InvalidDataException ex) { Check(true, name, ex.Message); }
                    catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
                }
                catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
            }
            using (var server = new FakeDbusServer())
            {
                const string name = "LC-9 dbus socket: big-endian ('B') reply is rejected by ReadMessage, never decoded as little-endian";
                server.Handler = (hdr, raw, send) =>
                {
                    if (DbusTestFrames.Member(hdr) == "Hello")
                    {
                        send(DbusTestFrames.Reply(hdr.Serial, 950, "s", DbusTestFrames.StringBody(HelloReplyName)));
                        return;
                    }
                    var be = DbusTestFrames.Reply(hdr.Serial, 951, "s", DbusTestFrames.StringBody("big"));
                    be[0] = (byte)'B';
                    send(be);
                };
                try
                {
                    using var conn = DbusConnection.ConnectTcp("127.0.0.1", server.Port, TimeSpan.FromSeconds(3));
                    try
                    {
                        var r = conn.Call("dest.A", "/obj", "iface.A", "Echo", null, null, TimeSpan.FromSeconds(2));
                        Check(false, name, "call returned " + (r.Count > 0 ? r[0].AsString() : "(empty)"));
                    }
                    catch (InvalidDataException ex) { Check(true, name, ex.Message); }
                    catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
                }
                catch (Exception ex) { Check(false, name, ex.GetType().Name + ": " + ex.Message); }
            }
        }

        Console.WriteLine($"TESTS: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    // ---------- Linux Coder regressions: two-app fake AT-SPI desktop ----------
    private sealed class FakeDesktop
    {
        public AtSpiClient.FakeTransport Fake { get; } = new();
        public const string AppBus = ":1.42";
        public const string AppPath = "/org/a11y/atspi/accessible/app42";
        public const string OkPath = "/org/a11y/atspi/accessible/app42/ok";
        public const string EntryPath = "/org/a11y/atspi/accessible/app42/search";
        public const string DelPath = "/org/a11y/atspi/accessible/app42/del";
        public const string App2Bus = ":1.99";
        public const string App2Path = "/org/a11y/atspi/accessible/app99";
        public const string OtherOkPath = "/org/a11y/atspi/accessible/app99/ok";
        public bool? SetTextResult { get; set; } = true;
        public bool? DoActionResult { get; set; } = true;
        public int DoActionCount => Fake.Calls.Count(c => c.Member == "DoAction");
    }

    // Independent hand-built fixture state for a two-application AT-SPI tree:
    // app "Notes" (:1.42) with GoodBtn/Search/Delete, app "OtherApp" (:1.99)
    // with OtherBtn. Uses the same fake members the dispatcher already calls.
    private static FakeDesktop BuildFakeDesktop()
    {
        var d = new FakeDesktop();
        DbusConnection.DbusValue S(string v) => DbusConnection.DbusValue.FromString(v);
        DbusConnection.DbusValue U(uint v) => DbusConnection.DbusValue.FromUInt32(v);
        DbusConnection.DbusValue B(bool v) => new() { Signature = "b", Value = v };
        DbusConnection.DbusValue Ref(string b, string p) =>
            new() { Signature = "(so)", Value = new List<DbusConnection.DbusValue> { S(b), S(p) } };
        DbusConnection.DbusValue Arr(params DbusConnection.DbusValue[] items) =>
            new() { Signature = "av", Value = items };
        DbusConnection.DbusValue Rect(int x, int y, int w, int h) => new()
        {
            Signature = "(iiii)",
            Value = new List<DbusConnection.DbusValue>
            {
                DbusConnection.DbusValue.FromInt32(x), DbusConnection.DbusValue.FromInt32(y),
                DbusConnection.DbusValue.FromInt32(w), DbusConnection.DbusValue.FromInt32(h)
            }
        };
        d.Fake.Handler = (bus, path, member) => member switch
        {
            "Get" when path == FakeDesktop.AppPath => new[] { S("Notes") },
            "Get" when path == FakeDesktop.OkPath => new[] { S("GoodBtn") },
            "Get" when path == FakeDesktop.EntryPath => new[] { S("Search") },
            "Get" when path == FakeDesktop.DelPath => new[] { S("Delete") },
            "Get" when path == FakeDesktop.App2Path => new[] { S("OtherApp") },
            "Get" when path == FakeDesktop.OtherOkPath => new[] { S("OtherBtn") },
            "GetRoleName" when path == FakeDesktop.AppPath || path == FakeDesktop.App2Path => new[] { S("application") },
            "GetRoleName" when path == FakeDesktop.EntryPath => new[] { S("entry") },
            "GetRoleName" => new[] { S("push button") },
            "GetRole" when path == FakeDesktop.AppPath || path == FakeDesktop.App2Path => new[] { U(75) },
            "GetRole" when path == FakeDesktop.EntryPath => new[] { U(79) },
            "GetRole" => new[] { U(43) },
            "GetState" when path == FakeDesktop.AppPath || path == FakeDesktop.App2Path => new[] { Arr(U(23)) },
            "GetState" => new[] { Arr(U(23), U(24), U(11)) },
            "GetInterfaces" when path == FakeDesktop.OkPath || path == FakeDesktop.DelPath || path == FakeDesktop.OtherOkPath =>
                new[] { Arr(S("org.a11y.atspi.Action")) },
            "GetInterfaces" when path == FakeDesktop.EntryPath =>
                new[] { Arr(S("org.a11y.atspi.EditableText")) },
            "GetInterfaces" => new[] { Arr() },
            "GetChildren" when path == AtSpiClient.DesktopRootObjectPath =>
                new[] { Arr(Ref(FakeDesktop.AppBus, FakeDesktop.AppPath), Ref(FakeDesktop.App2Bus, FakeDesktop.App2Path)) },
            "GetChildren" when path == FakeDesktop.AppPath =>
                new[] { Arr(Ref(FakeDesktop.AppBus, FakeDesktop.OkPath), Ref(FakeDesktop.AppBus, FakeDesktop.EntryPath), Ref(FakeDesktop.AppBus, FakeDesktop.DelPath)) },
            "GetChildren" when path == FakeDesktop.App2Path =>
                new[] { Arr(Ref(FakeDesktop.App2Bus, FakeDesktop.OtherOkPath)) },
            "GetChildren" => new[] { Arr() },
            "GetExtents" => new[] { Rect(10, 20, 80, 30) },
            "GetNActions" => new[] { DbusConnection.DbusValue.FromInt32(1) },
            "GetActionName" => new[] { S("click") },
            "DoAction" => d.DoActionResult is bool doOk ? new[] { B(doOk) } : Array.Empty<DbusConnection.DbusValue>(),
            "SetTextContents" => d.SetTextResult is bool setOk ? new[] { B(setOk) } : Array.Empty<DbusConnection.DbusValue>(),
            _ => Array.Empty<DbusConnection.DbusValue>()
        };
        return d;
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
