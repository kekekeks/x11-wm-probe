# x11-wm-probe

`x11-wm-probe` checks whether an X11 window manager (WM) survives the X11 protocol patterns that Avalonia applications use.
It also records WM crashes, WM restarts and `PropertyNotify` storms on the root window.

The tool has four parts:

1. **Monitor.** A separate X connection watches the root window. It reports:
   - when the WM disappears, appears or is replaced (`WM_S0` selection owner and `_NET_SUPPORTING_WM_CHECK`),
   - WM restart storms: 3 or more `_NET_SUPPORTING_WM_CHECK` changes per second, which is what a crash-looping WM causes,
   - busy root window: 100 or more `PropertyNotify` events per second for one other atom. A busy WM or panel can cause this (client lists, active window), so it is only a note, not a failure,
   - processes of the current user that exit and start again with the same command line (a restart or a crash loop).
2. **Repro.** A plain Xlib client (no toolkit) does the patterns one at a time. Each step closes its windows when it ends (unmap, then destroy). After each step, the tool checks whether the WM is still the same process.
3. **Avalonia check.** As a final check, the tool starts an Avalonia "Hello, World!" application in a child process. The application maximizes, goes fullscreen, minimizes, restores, shows a modal dialog, hides and shows again. The tool also reports if the UI thread of the application gets blocked.

   Before the window state tour, the application stays idle for 8 seconds. In this time, the tool does a fix check for the `_NET_SUPPORTING_WM_CHECK` feedback loop:
   1. The tool counts the notifications for 2 seconds. A correct application causes none.
   2. The tool reads the root `_NET_SUPPORTING_WM_CHECK` 20 times from its own connection.
   3. The tool counts the notifications for 4 seconds after the reads.

   A server like OpenText Exceed TurboX sends one notification for each read. If the application reads the property again for each notification, the count grows without limit. The summary shows one of these verdicts:
   - `FIX CONFIRMED`: the server sends a notification for each read, and the application does not react to them.
   - `FEEDBACK LOOP PRESENT`: the application reacts to the notifications with more reads.
   - `This environment cannot confirm the fix`: the server does not send a notification for each read.
4. **Log.** All output goes to the console and to a log file.

## Build

You need the .NET 8 SDK or later.

```sh
dotnet build -c Release
```

To make one binary that runs without an installed .NET runtime:

```sh
./publish.sh              # out/linux-x64/x11-wm-probe
./publish.sh linux-arm64  # out/linux-arm64/x11-wm-probe
```

The Avalonia check uses Avalonia 12.2.0. To test the Avalonia version that your application uses, add `-p:AvaloniaVersion=<version>`. For example:

```sh
./publish.sh linux-x64 -p:AvaloniaVersion=11.3.0
```

To test the packages of an Avalonia pull request, use `publish-pr.sh`. The "NuGet packages" comment of the pull request gives the package version. For example:

```sh
./publish-pr.sh 23213 12.3.999-cibuild0102058-alpha   # out/pr-23213-linux-x64/x11-wm-probe
```

## Run

Run the tool in the X11 session that has the problem:

```sh
./x11-wm-probe
```

The full run takes about 2 minutes. During the run, test windows open and close. Do not use the desktop during the run.

Some invisible 1x1 helper windows stay until the end of the run, because they are part of the test.

When the run is complete, send the log file (`x11-wm-probe-<time>.log` in the current directory) to the Avalonia team.

### Useful options

| Option | Description |
|---|---|
| `--list-steps` | Show the repro steps. |
| `--steps a,b` | Run only the given repro steps. |
| `--hold 60` | Keep the windows of all steps open, and wait 60 seconds at the end. Use this time to restart the WM, so that the WM must adopt the existing windows. |
| `--monitor-only` | Only monitor until Ctrl+C. Use this mode while you run your own application. |
| `--watch <name>` | Treat a restart of this process as an alert. The WM and the compositor are alerts automatically. |
| `--skip-repro`, `--skip-avalonia` | Skip a part of the run. |
| `--avalonia-plain` | The Avalonia application only opens and closes. |
| `--storm-threshold <n>` | `_NET_SUPPORTING_WM_CHECK` changes per second that count as a WM restart storm (default 3). |
| `--busy-threshold <n>` | `PropertyNotify` events per second for one other atom that the log notes as a busy root window (default 100). |
| `--log <path>` | Write the log to a different file. |

Run `./x11-wm-probe --help` to see all options.

### Exit code

| Code | Meaning |
|---|---|
| 0 | No WM change, storm or process restart. |
| 1 | The tool found a WM change, a WM restart storm, a process restart or a feedback loop. Read the `ALERT` lines in the log. |
| 2 | The tool cannot open the X display. |

## Repro steps

| Step | Pattern |
|---|---|
| `property-read-feedback` | Reads `_NET_SUPPORTING_WM_CHECK` with different request shapes, other WM properties and the property lists, 20 times each. For each, it counts the root `PropertyNotify` events of every atom that the reads cause. |
| `notification-read-loop` | Reacts to each `_NET_SUPPORTING_WM_CHECK` notification with the reads that Avalonia 12.2 does, at once, then limited to once per 100 ms. 3 seconds each. |
| `conventional-window` | Control step: a conventional window. If the WM fails here, the problem is not specific to Avalonia. |
| `no-wm-hints` | A window without `WM_HINTS`. |
| `premap-state-messages` | `_NET_WM_STATE` and `_NET_ACTIVE_WINDOW` client messages for windows that are not mapped. |
| `empty-net-wm-state` | A zero-length `_NET_WM_STATE` property. |
| `hints-churn` | Many rewrites of `WM_NORMAL_HINTS` and `_MOTIF_WM_HINTS`. |
| `utf8-in-string-wm-name` | `WM_NAME` of type `STRING` with UTF-8 data. |
| `big-icon` | A 128x128 `_NET_WM_ICON` (64 KB). |
| `helper-windows` | Unmapped 1x1 top-level windows without properties. They stay open until the end. |
| `state-tour` | Maximize, fullscreen and normal requests, which include requests to remove `_NET_WM_STATE_HIDDEN`. |
| `minimize-restore` | Restore from minimized: the client writes `_NET_WM_STATE` while the window is iconic. |
| `modal-dialog` | A disabled owner (`WM_HINTS` input=False, fixed size) and a transient dialog that is destroyed while mapped. |
| `destroy-mapped` | The sync counter is destroyed, then the mapped window is destroyed without an unmap. |
| `map-destroy-race` | A window is mapped and destroyed at once, 20 times. |
| `hide-show` | Unmap with a synthetic `UnmapNotify`, then map again. |
| `override-redirect-popup` | Override-redirect popups that have `WM_PROTOCOLS` and a sync counter. |
| `sync-without-counter` | `_NET_WM_SYNC_REQUEST` in `WM_PROTOCOLS` without a counter. |
| `avalonia-like-window` | The full window creation sequence of an Avalonia window. |
| `client-disconnect` | The client disconnects while a window is still mapped. This step always runs last. |

## Manual check without the probe

These commands show if reading `_NET_SUPPORTING_WM_CHECK` makes the X server rewrite it. Each command stops after 5 seconds.

```sh
# Idle rewrites, no reader (normal server: 0)
timeout 5 xev -root -event property > xev.txt; grep -c _NET_SUPPORTING_WM_CHECK xev.txt

# xprop reads the property again after each change (normal server: 1 line)
timeout 5 xprop -root -spy _NET_SUPPORTING_WM_CHECK > spy.txt; wc -l spy.txt

# Control: a property that is not involved (expect a few lines)
timeout 5 xprop -root -spy _NET_ACTIVE_WINDOW > spy-active.txt; wc -l spy-active.txt
```

If the second command writes thousands of lines and the others do not, each read of the property makes the server rewrite it.

## Requirements

- Linux with an X11 session (`DISPLAY` must be set).
- `libX11.so.6` and `libXext.so.6`.
- `libXRes.so.1` (optional). It lets the tool find the WM process when the WM does not set `_NET_WM_PID`.
