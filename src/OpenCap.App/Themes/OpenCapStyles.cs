using AwAUI.Css;
using AwAUI.UI;

namespace OpenCap.App.Shell;

/// <summary>Clean studio stylesheet layered strictly on AwA.Arc OKLCH design tokens.</summary>
public static class StudioStyles
{
    public const string Css = """
        .oc-root {
            width: 100%; height: 100%;
            display: flex; flex-direction: row;
            background: var(--arc-background);
            color: var(--arc-foreground);
            font-size: 13px; overflow: hidden;
        }
        .oc-sidebar {
            width: 212px; flex-shrink: 0;
            display: flex; flex-direction: column;
            background: var(--arc-surface-muted);
            border-right: 1px solid var(--arc-border);
            padding: 14px 10px; gap: 12px;
        }
        .oc-brand {
            display: flex; flex-direction: row; align-items: center; gap: 10px;
            padding: 2px 6px 8px 6px;
        }
        .oc-brand-icon { width: 32px; height: 32px; border-radius: 8px; flex-shrink: 0; }
        .oc-brand-title { font-size: 15px; font-weight: 700; color: var(--arc-foreground); white-space: nowrap; }
        .oc-brand-sub { font-size: 11px; color: var(--arc-text-muted); white-space: nowrap; }
        .oc-nav { display: flex; flex-direction: column; gap: 4px; flex: 1; min-height: 0; }
        .oc-nav-btn {
            display: flex; flex-direction: row; align-items: center; gap: 10px;
            width: 100%; min-height: 38px; padding: 8px 12px;
            border-radius: 9px; background: transparent;
            color: var(--arc-text-secondary); font-size: 13.5px; font-weight: 500;
            border: 1px solid transparent; cursor: pointer;
        }
        .oc-nav-btn:hover { background: var(--arc-ghost-raised-hover); color: var(--arc-foreground); }
        .oc-nav-btn-active {
            background: var(--arc-accent-subtle); color: var(--arc-accent);
            border-color: rgba(37, 84, 217, 0.24); font-weight: 650;
        }
        .oc-nav-sep { height: 1px; background: var(--arc-border-subtle); margin: 6px 4px; }
        .oc-side-card {
            background: var(--arc-surface); border: 1px solid var(--arc-border-subtle);
            border-radius: 10px; padding: 9px 10px;
            display: flex; flex-direction: column; gap: 4px; cursor: pointer;
        }
        .oc-side-card:hover { border-color: var(--arc-border-strong); }

        .oc-main { flex: 1; min-width: 0; min-height: 0; display: flex; flex-direction: column; overflow: hidden; }
        .oc-topbar {
            height: 50px; flex-shrink: 0;
            display: flex; flex-direction: row; align-items: center; justify-content: space-between;
            padding: 0 20px; background: var(--arc-surface); border-bottom: 1px solid var(--arc-border);
        }
        .oc-topbar-title { font-size: 15px; font-weight: 700; color: var(--arc-foreground); }
        .oc-topbar-sub { font-size: 12px; color: var(--arc-text-muted); white-space: nowrap; }
        .oc-pill {
            display: flex; flex-direction: row; align-items: center; gap: 7px;
            padding: 4px 11px; border-radius: 999px;
            background: var(--arc-surface-muted); border: 1px solid var(--arc-border);
            font-size: 12px; color: var(--arc-text-secondary);
        }
        .oc-pill-rec { background: var(--arc-danger-subtle); border-color: var(--arc-danger); color: var(--arc-danger); font-weight: 650; }
        .oc-dot { width: 7px; height: 7px; border-radius: 999px; background: var(--arc-text-muted); flex-shrink: 0; }
        .oc-dot-rec { background: var(--arc-danger); }
        .oc-dot-ok { background: var(--arc-success); }

        .oc-page { flex: 1; min-width: 0; min-height: 0; display: flex; flex-direction: column; overflow: hidden; }
        .oc-scroll { flex: 1; min-width: 0; min-height: 0; overflow-y: auto; }
        .oc-card {
            background: var(--arc-surface); border: 1px solid var(--arc-border);
            border-radius: 12px; padding: 14px 16px;
            display: flex; flex-direction: column; gap: 10px;
        }
        .oc-card-flush {
            background: var(--arc-surface); border: 1px solid var(--arc-border);
            border-radius: 12px; display: flex; flex-direction: column; overflow: hidden;
        }
        .oc-card-head {
            background: var(--arc-surface-muted); border-bottom: 1px solid var(--arc-border-subtle);
            padding: 10px 14px; display: flex; flex-direction: row;
            align-items: center; justify-content: space-between; gap: 8px;
        }
        .oc-subcard {
            background: var(--arc-surface-muted); border: 1px solid var(--arc-border-subtle);
            border-radius: 9px; padding: 10px 12px;
            display: flex; flex-direction: column; gap: 6px;
        }

        /* Two-screen Recording Workbench */
        .oc-rec-screen1 {
            display: flex; flex-direction: row; gap: 14px; flex-shrink: 0;
            padding: 16px 20px 10px 20px; min-height: 520px;
        }
        .oc-rec-left { flex: 1.7; min-width: 0; display: flex; flex-direction: column; }
        .oc-rec-right { flex: 1; min-width: 300px; max-width: 400px; display: flex; flex-direction: column; gap: 10px; }
        .oc-rec-screen2 {
            display: flex; flex-direction: row; gap: 14px; flex-shrink: 0;
            padding: 6px 20px 22px 20px; height: 460px; align-items: stretch;
        }
        .oc-rec-pane-card {
            height: 100%; min-width: 0; min-height: 0;
            background: var(--arc-surface); border: 1px solid var(--arc-border);
            border-radius: 12px; display: flex; flex-direction: column; overflow: hidden;
        }
        .oc-stage {
            flex: 1; min-height: 360px; background: #0c1018;
            display: flex; align-items: center; justify-content: center;
            position: relative; overflow: hidden;
        }
        .oc-stage-badge {
            position: absolute; top: 12px; right: 12px;
            background: rgba(12, 16, 24, 0.78); border: 1px solid rgba(255,255,255,0.18);
            color: #f1f5f9; border-radius: 999px; padding: 3px 10px; font-size: 11px; font-weight: 600;
        }

        /* Library split */
        .oc-toolbar {
            flex-shrink: 0; display: flex; flex-direction: row; align-items: center; gap: 10px;
            padding: 10px 20px; background: var(--arc-surface); border-bottom: 1px solid var(--arc-border);
        }
        .oc-split { flex: 1; min-width: 0; min-height: 0; display: flex; flex-direction: row; overflow: hidden; }
        .oc-list-pane {
            width: 288px; flex-shrink: 0; display: flex; flex-direction: column; gap: 6px;
            padding: 10px; background: var(--arc-surface-muted); border-right: 1px solid var(--arc-border);
            min-height: 0; overflow-y: auto;
        }
        .oc-detail-pane {
            flex: 1; min-width: 0; min-height: 0; display: flex; flex-direction: column;
            gap: 10px; padding: 14px 18px; background: var(--arc-surface); overflow: hidden;
        }

        /* Rows & waveform */
        .oc-item {
            display: flex; flex-direction: column; gap: 3px; width: 100%;
            padding: 9px 11px; border-radius: 9px;
            background: var(--arc-surface); border: 1px solid var(--arc-border-subtle);
            color: var(--arc-foreground); cursor: pointer;
        }
        .oc-item:hover { border-color: var(--arc-border-strong); }
        .oc-item-active { background: var(--arc-accent-subtle); border-color: var(--arc-accent); }
        .oc-seg {
            display: flex; flex-direction: row; align-items: flex-start; gap: 10px;
            padding: 9px 12px; border-radius: 8px;
            background: var(--arc-surface); border: 1px solid var(--arc-border-subtle);
        }
        .oc-seg-del { opacity: 0.45; background: var(--arc-danger-subtle); border-color: var(--arc-danger); }
        .oc-seg-time { font-family: Consolas, "Cascadia Mono", monospace; font-size: 11.5px; color: var(--arc-accent); min-width: 52px; cursor: pointer; }
        .oc-waveform {
            height: 60px; background: var(--arc-surface-muted); border: 1px solid var(--arc-border-subtle);
            border-radius: 9px; display: flex; flex-direction: row; align-items: center;
            gap: 2px; padding: 6px 8px; overflow: hidden;
        }
        .oc-wave-bar { flex: 1; min-width: 2px; border-radius: 2px; background: var(--arc-accent); cursor: pointer; }

        .oc-meter-track { flex: 1; height: 8px; border-radius: 999px; background: var(--arc-border); overflow: hidden; }
        .oc-meter-fill { height: 100%; border-radius: 999px; background: var(--arc-accent); }
        .oc-meter-fill-ok { background: var(--arc-success); }
        .oc-timer { font-family: Consolas, "Cascadia Mono", monospace; font-size: 20px; font-weight: 700; color: var(--arc-foreground); }
        .oc-mono { font-family: Consolas, "Cascadia Mono", monospace; }
        .oc-h1 { font-size: 17px; font-weight: 700; color: var(--arc-foreground); }
        .oc-h2 { font-size: 13.5px; font-weight: 650; color: var(--arc-foreground); }
        .oc-caption { font-size: 11.5px; color: var(--arc-text-muted); line-height: 1.45; }
        .oc-accent { color: var(--arc-accent); font-weight: 600; }
        .oc-row { display: flex; flex-direction: row; align-items: center; gap: 8px; }
        .oc-row-wrap { display: flex; flex-direction: row; flex-wrap: wrap; align-items: center; gap: 8px 12px; }
        .oc-col { display: flex; flex-direction: column; gap: 8px; }
        .oc-grow { flex: 1; min-width: 0; min-height: 0; }
        .oc-grid-2 { display: flex; flex-direction: row; gap: 12px; }
        .oc-grid-2 > * { flex: 1; min-width: 0; }
        .oc-empty { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 8px; padding: 28px 18px; text-align: center; }
        .oc-icon-box {
            width: 44px; height: 44px; border-radius: 11px;
            background: var(--arc-accent-subtle); border: 1px solid rgba(37,84,217,0.22);
            display: flex; align-items: center; justify-content: center;
        }

        /* Spacious full-window visual thumbnail picker modal */
        .oc-modal-backdrop {
            position: fixed; top: 0; left: 0; right: 0; bottom: 0;
            background: rgba(12, 16, 24, 0.56);
            display: flex; align-items: center; justify-content: center;
            padding: 28px; z-index: 900;
        }
        .oc-modal {
            width: 100%; max-width: 1180px; height: 86%;
            background: var(--arc-surface); border: 1px solid var(--arc-border);
            border-radius: 14px; display: flex; flex-direction: column; overflow: hidden;
            box-shadow: 0 24px 64px rgba(0, 0, 0, 0.32);
        }
        .oc-thumb-grid {
            display: flex; flex-direction: row; flex-wrap: wrap; gap: 14px;
            padding: 16px 20px; align-content: flex-start;
        }
        .oc-thumb-card {
            width: 344px; flex-grow: 1; max-width: 380px;
            display: flex; flex-direction: column; gap: 8px;
            padding: 10px; border-radius: 11px;
            background: var(--arc-surface-muted); border: 2px solid var(--arc-border-subtle);
            cursor: pointer;
        }
        .oc-thumb-card:hover { border-color: var(--arc-accent); background: var(--arc-surface); }
        .oc-thumb-card-active { border-color: var(--arc-accent); background: var(--arc-accent-subtle); }
        .oc-thumb-box {
            width: 100%; height: 186px; border-radius: 7px;
            background: #0c1018; overflow: hidden;
            display: flex; align-items: center; justify-content: center;
        }
        .oc-tx-head {
            flex-shrink: 0;
            background: var(--arc-surface-muted); border-bottom: 1px solid var(--arc-border-subtle);
            padding: 10px 14px; display: flex; flex-direction: column; gap: 6px;
        }
        .oc-tx-head-row {
            display: flex; flex-direction: row; flex-wrap: wrap;
            align-items: center; justify-content: space-between; gap: 6px 12px;
        }
        .oc-tx-group {
            display: flex; flex-direction: row; align-items: center; gap: 8px;
            flex-shrink: 0; white-space: nowrap;
        }
        .oc-tx-group-right {
            display: flex; flex-direction: row; align-items: center; gap: 8px;
            flex-shrink: 0; white-space: nowrap; margin-left: auto;
        }
        .oc-nowrap { white-space: nowrap; flex-shrink: 0; }
        .oc-tx-subbar {
            font-size: 11.5px; color: var(--arc-text-muted); line-height: 1.4;
            overflow: hidden;
        }
        """;

    private static StyleSheet? s_sheet;

    public static void Register(Application app)
    {
        s_sheet ??= StyleSheet.Parse(Css, "opencap-studio");
        if (!app.Styles.Contains(s_sheet))
            app.AddStyleSheet(s_sheet);
    }
}
