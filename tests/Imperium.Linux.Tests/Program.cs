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
            throw new AtSpiClient.AtSpiException("no_atspi_bus", "fake: no desktop in test"));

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

        // While that pending is active, even a Safe read is frozen.
        var frozen = dispatcher.Dispatch(new ImperiumRequest { Command = "status" });
        Check(!frozen.Ok && frozen.Code == "pending_active",
            "dispatcher: Safe command frozen while pending active", $"code={frozen.Code}");

        // pending_status lookup works while frozen (and cannot approve).
        var status = dispatcher.Dispatch(new ImperiumRequest { Command = "pending_status", PendingId = confirm.PendingId });
        Check(status.Ok && status.PendingStatus == "pending",
            "dispatcher: pending_status lookup allowed while frozen", $"ok={status.Ok} st={status.PendingStatus}");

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

        Console.WriteLine($"TESTS: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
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
