# Waypoint Queue Plus

An expanded fork of PrinceOfPluto's MIT-licensed [Waypoint Queue](https://github.com/PrinceOfPluto/WaypointQueue) for Railroader 0.6.3+, adding a cleaner compact UI, smart detour rerouting, queue pause and history, load-status and brake-pipe orders, and two-way cooperation with [Conductor](https://github.com/jamesplotts/conductor).

![Waypoint Queue Plus waypoint window: compact cards, active-queue switcher, and recent history](docs/waypoint-window.jpg)

> **Note:** Waypoint Queue Plus replaces `princeofpluto/waypointqueue` (`Info.json` marks them incompatible) and automatically loads your existing Waypoint Queue save data, saved routes, settings, and keybindings. Disable or remove the original Waypoint Queue before enabling Waypoint Queue Plus.

## What's New Over Waypoint Queue 2.2.2

### Window & UI
- **Easy entry points everywhere:** Open any locomotive's queue from its **right-click context menu (Waypoint Queue)**, the **queue button on every Engine Roster row**, the AE Waypoint HUD button, or `Ctrl+G`.
- **Clean progressive-disclosure cards:** Queued waypoints #2+ collapse to a crisp single-line summary, and expanded cards show only active orders plus a compact **`+ Couple` / `+ Cut` / `+ Wait` / `+ Speed` / `+ Refuel` / `+ MoW` / `⋯`** action bar (classic show-all-toggles layout remains available in Settings).
- **Pinned top status & bottom quick-add bar:** Always-visible **live AE Engineer status**, **Repeat** / **Loop…** / **Smart ABS** quick toggles at the top, and **`+ Track`** (nearest-first searchable industry/repair/passenger-station picker), **`+ Refuel`** (nearest-first coal/water/diesel picker with threshold), **`+ Deliver`** (one-click waybill delivery planner when hauling cars with active waybills), **`+ Turn`** (automated turntable moves), **`Copy` / `Paste`** queue transfer, and **`Routes`** pinned at the bottom.
- **Visual consist forecast & future-length waypoint picker:** Couple, cut, and run-around waypoint cards render a compact color-coded **`before → after`** car silhouette strip (faded = left behind, amber underline = newly coupled, red arrow = problem, full car-by-car hover tooltip), and placing new waypoints while the Waypoints window is open previews the projected *future* train length after earlier queued cuts and couplings.
- **Plan before moving (optional):** Enable **Plan before moving** in Settings to start new queues paused whenever you add the first waypoint while the Waypoints window is open — configure cuts, waits, and repeats calmly, then click **Start**.
- **Active-queues switcher:** Switch directly between any locomotives that have queued waypoints (with count and `[Paused]`, `[Yielding]`, `[ERR]` indicators) from the top of the Waypoints window.
- **In-world queued waypoint markers:** Highlights queued waypoint positions on the track for the selected locomotive (toggleable in Settings or the header menu).
- **Route distance, ETA, and reversal warning:** Shows remaining distance and rough ETA on the active waypoint, plus an amber reversal indicator with a one-click **Reroute** button when Auto Engineer plans reversals.
- **Inline error recovery:** **Retry**, **Skip**, **Reroute**, and **Details** buttons right on the waypoint card when an error pauses execution.
- **Consist cut preview:** Uncouple steps preview which cars in the current consist match the cut before the train arrives.
- **Quick workflow actions:** **Add industry track…** (searchable picker without moving the camera), **Save queue as route…**, **Append saved route…**, **Duplicate waypoint**, **Reverse queue order**, a **Key Bindings & Help** window (`?` / **Keys**) with live rebinding, and a collapsible **Recent history** log per locomotive.

### Operations & Routing
- **Pause / Resume & Hold after current:** Pause any locomotive's queue without losing its waypoints, or check **Hold after current** to stop automatically after waypoint #1 completes. Optional setting makes the vanilla **Stop** button pause instead of deleting waypoint #1.
- **Smart detour auto-reroute:** When Auto Engineer locks in a multi-reversal detour around a moving train that was temporarily blocking the main, WQP automatically reroutes once the direct track clears (only when a strictly cleaner path opens).
- **Uncouple by load status:** Cut or pickup/dropoff **Loaded cars**, **Empty cars**, or **Completed waybills**.
- **Wait until brake pipe charged:** Hold after coupling until the consist's brake pipe reaches your target pressure (default 65 psi, configurable 45–85 psi) with live PSI status.
- **MoW & work-train automation:** Wait until **loaded / unloaded** (with automatic MoW no-waybill completion), wait until **repaired** on a repair track, wait until **MoW work done** (with optional continue-on-out-of-materials for reload loops), and per-waypoint **MoW work cars** Enable/Disable + Maintain-to-Class control.
- **Repeat queues, route chaining & Smart ABS signals:** Toggle **Repeat queue** (with optional max laps, stop clock time `HH:MM`, and **Then run route** chaining), **Until morning / tomorrow** waits, **Only refuel below X%** thresholds, **Max** track-limit speed preset, and opt-in **Smart ABS signals** to pass red ABS interlocking signals safely when clear.
- **Smart switching, turntables, waybill deliveries & passenger polish:** Automated bypass-checked **Run-Around**, **Smart Dead-End Entrance**, **Couple Back / Couple to Cut from Waypoint #N**, **Back-Off-to-Recouple** recovery, **Wait until train passes (meet / overtake)**, **Wait until train has N cars**, automated **Turntable Orders** (180°, Stall, Lead, Front/Tender first), one-click **Deliver Waybills** (`+ Deliver`), and **Passenger Station Stops** (Shortest route / Main track / Siding selection, platform pass-through alignment, automatic coach destination ticking, and **Wait until coaches are full** with optional leave-by clock time).

### Two-Way Cooperation with Conductor
- **Aware Waypoints window:** Selecting a Conductor-driven engine shows its live Conductor status with **Open Conductor** and **Pause & Queue Orders** (which pauses Conductor, lets you queue custom switching/detour steps, and automatically resumes Conductor when the queue finishes).
- **Freight yields to Conductor trains:** Optional **Yield to Conductor** toggle lets freight trains take a passing siding for oncoming Conductor passenger trains (and Conductor 0.2.20+ holds the main when it sees a WQP freight yielding for it).
- **Wait for Conductor train:** Hold at a waypoint until a chosen Conductor train (or any Conductor train) passes.
- **Start Conductor after waypoint:** Hand off an assembled train directly to Conductor at the end of a queue or route.
- **Custom overnight layup & morning startup routes (with Conductor 0.2.20+):** Pick any saved WQP route as a Conductor train's **Layup Route (WQP)** or **Startup Route (WQP)** under Conductor's **Lay Up Overnight** section.

### Fixes Included
- Records junction turns and plans posed waypoints on `Graph.Shared.Current` (fixes 0.6.3 posed-waypoint placement refusals on disabled/unbuilt branches).
- Eliminates `Cannot RebuildWithScroll on WaypointWindow with a null custom window` log spam when clicking cars while the Waypoints window is closed.
- Fixes `RouteManagerWindow` null-window guard and makes route search case-insensitive across both route name and section.
- Eliminates duplicate `CancelActiveOrders` calls on waypoint completion.

## Installation

1. In Railroader, enable **Preferences > Features > Experimental > Allow Unsafe DLL Mods**.
2. Disable or uninstall the original **Waypoint Queue** mod (`princeofpluto/waypointqueue`).
3. Install `WaypointQueuePlus_<version>.zip` with [Switchyard](https://github.com/jamesplotts/switchyard) (or unzip into `Documents/Railroader/Mods/`).
4. Enable **Waypoint Queue Plus** on the main menu's **Mods** screen.

## Credits & License

Based on [Waypoint Queue](https://github.com/PrinceOfPluto/WaypointQueue) by **PrinceOfPluto** (MIT License). Waypoint Queue Plus additions by **jamesplotts** (MIT License). Load/repair progress and Smart ABS signal passing adapted from [Train Orders](https://github.com/paladin2005/qbanrambo-railroader-mods) by **QbanRambo** (MIT License). Uses Harmony by Andreas Pardeike (MIT License). See [LICENSE](LICENSE) and [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

## Changelog

### 0.9.12 (2027-01-02)
- **Choose or flip which end of a target car to couple to:**
  - Added a **`Flip car end`** button right on the `Couple to <Car> (F/R)` row (and **`Flip target car end`** in the waypoint gear menu) for direct couple waypoints so you can swap between a car's `F` and `R` couplers anytime without waiting or re-clicking.
  - Added a **`Car end`** selector (**Auto (nearest)**, **Opposite (far end)**, **Front end (F)**, **Rear end (R)**) to **`Then couple → To a specific car`** orders (and wired it into `CouplingService`, `ConsistForecastService`, and `WaypointDescriber`) so you can pre-queue coupling to the exact side of a car before it even arrives at its spot.
  - Updated `SmartSwitchingService.TryPlanQueuedCoupleOrder` to exhaust both strict and relaxed routing passes on the explicitly chosen car end before ever falling back to the opposite end.
- **Clean interchange names on waypoints:**
  - `WaypointDescriber` now detects `Interchange` / `InterchangedIndustryLoader` contract components sharing an interchange's `TrackSpans` and displays the clean interchange name (e.g. `East Whittier Interchange`) instead of the first off-map customer contract (`East Whittier Interchange to Atlantic Aggregates`).
- **Clearer post-coupling `+ Pickup` / `+ Dropoff` & `All` button behavior:**
  - Replaced the single ambiguous `+ Cut` quick-action chip on coupling waypoints with explicit **`+ Pickup`** and **`+ Dropoff`** chips.
  - Clicking **`All`** while in post-coupling **Pickup** mode now automatically switches **After coupling** to **Dropoff** (`All except locomotives`) so clicking `All` leaves all cars instead of doing a no-op pickup-all.
  - Waypoint descriptions now distinguish `drop off ...` vs `pick up ...` vs `cut ...` in the header summary.
- **`+ Deliver` now works with already-spotted cars:**
  - `WaybillDeliveryService` now includes freight/passenger cars whose waybill is `Completed` while still carrying a valid `Destination` (tagging them `[re-spot]` in the Deliver modal) so you can easily re-deliver spotted cars that had to be pulled out to reach other cars on the same track.
- **Fixed coupling to a car the locomotive is already sitting up against (`"Already positioned at waypoint."`):**
  - Patched Railroader's `AutoEngineerDestinationPicker` (and WQP's `WaypointPicker`) so clicking an adjacent uncoupled car is no longer blocked at placement time by `"Already positioned at waypoint."` — the hover preview shows `Will back off and couple` and hands the couple order to WQP.
  - Saved `LocoWaypointState` before `SendToWaypoint`, unified proactive back-off recovery across direct couples, `CouplingService` (`Nearest` / `SpecificCar`), and `WaypointResolver` (`Couple Back`), and improved `SmartSwitchingService.TryPlanBackOff` to test multiple back-off distances (`10 m / 6 m / 4 m`) strictly away from the target car.

### 0.9.11 (2027-01-02)
- **`+ Deliver` works with planned (queued) consists:**
  - `WaybillDeliveryService` now reads the locomotive's projected consist from `ConsistForecastService` (including cars planned to be coupled/picked up by earlier waypoints and excluding cars already planned to be dropped off), tagging upcoming deliveries as `[planned]` in the Deliver modal so you can queue pickup + deliver steps in one pass without waiting for coupling to happen.
  - When a planned delivery executes after coupling completes, `SendToFirstWaypoint` automatically re-plans live track occupancy, capacity fit, and uncoupling direction against the actual coupled consist.
- **Added "Keep count" (`Keep X cars`) cutting mode:**
  - Added a **Keep count** uncoupling mode (and a one-click **`Keep` / `Cut`** toggle button right next to the `-` / `+` car-count buttons on both normal cuts and post-coupling dropoffs), letting you e.g. keep `1` car with the locomotive and cut the other `15` without clicking up to 15.
  - Supported across live uncoupling, post-coupling dropoffs, consist forecast strip, cut preview, and waypoint descriptions.
- **Fixed run-around moving the train back to the original waypoint after coupling:**
  - Cleared the transient run-around coupling order and refreshed AE's cached consist before updating waypoint state, jumped straight to post-run-around steps once the engine couples onto the far end, moved `TryResolveFuelingOrders`'s 0-mph check inside `CurrentlyRefueling` so non-refueling steps don't stall at 1 mph, and guarded `HostHandleQueueDidChange` against treating internal sub-maneuver updates as user waypoint edits.
- **Fixed false "Route to waypoint is blocked" on queued coupling steps (e.g. picking up L2/L1 after running around L3):**
  - Refreshed `AutoEngineerPlanner`'s cached consist (`UpdateCarsForAE`) immediately after coupling/run-around and before dispatching each waypoint so newly coupled cars are never treated as blocking obstacles.
  - Replaced raw `PosedWaypoint.CoupleOrder` dispatch in `SendToFirstWaypoint` with validated coupling planner `SmartSwitchingService.TryPlanQueuedCoupleOrder`, which resolves the target car's actual open coupler end, never forwards a failed `PlacementPlan` carrying blocked switch turns, and tests both travel directions and clear natural arrival turns.
  - Fixed `WaybillPickupService` (`+ Pickup`) to target the actual uncoupled outer coupler end (`PosedWaypoint.CouplerMark` + `CoupleToCarEnd`) instead of always using `targetCar.LocationF`.
- **Fixed spurious `[STUCK]` badge when starting a train:**
  - Cleared watchdog tracking whenever a queue is paused, resumed/started, in Manual mode, Conductor-driven, skipped, or dispatched to a new waypoint so stale stopped timers from before pausing never immediately fire `[STUCK]` on start.
  - Added a 12-real-second grace period alongside the game-minute threshold (preventing false triggers at high time acceleration while brakes release) and triggered `WaypointWindow.RebuildIfVisible()` inside `StuckWatchdogService.ClearLoco` so `[STUCK]` disappears from the window header immediately once the train moves.

### 0.9.10 (2027-01-01)
- **Fixed refueling alignment for MU & multi-car trains (e.g. Bryson coal/water):**
  - Replaced `RefuelService.GetRefuelLocation`'s stretched-consist length-difference formula (which suffered from coupler-slack error, curved-track chord error, a flipped `+0.5 m` sign when straddling the loader, and under-compensating for `AutoEngineerPlanner.IsUnderTrain`'s 1.0 m arrival trigger) with exact **live-delta track-graph positioning** measured directly from the fuel car's live load slot to the loader and stepped outward from the leading outer coupler (`PosedWaypoint.CouplerMark`).
  - If the fuel car is already aligned within 0.4 m of the loader, refueling begins immediately without an unnecessary move.
  - Closed-loop retries now perform a direct live-measured nudge on the first two retries instead of backing off 10 m and repeatedly targeting the same short spot; later retries back off gently at 10 mph rather than full 35 mph.

### 0.9.9 (2027-01-01)
- **Fixed game camera zooming while scrolling long gear/dropdown menus:**
  - Patched `GameInput.IsMouseOverGameWindow` so scroll-wheel input over open gear popup menus (`DropdownMenu`) or long dropdown lists (`TMP_Dropdown` / `ScrollRect`) that extend outside their parent window no longer zooms the Strategy or Fly camera while scrolling the menu.

### 0.9.8 (2027-01-01)
- **Fixed track ghost, consist forecast strip, and cut preview orientation:**
  - `ConsistForecastService` now resolves `wp.PoseIndex` and `wp.LocomotiveFrontEnd` using the exact same rules as `SendToFirstWaypoint`, fixing reversed ghost previews and inverted queue-panel consist/cut orientation after a locomotive's logical front flips (e.g. after coupling, run-around, wye, or turntable).
  - Fixed `WaypointPreviewer` fallback orientation check and avoided double-flipping `LocomotiveFrontEnd` when `PoseIndex` is active.
  - `ConsistForecastService` and the card's **Cut preview** now show a clear red warning when a normal cut starts at the locomotive end instead of silently pretending it would cut the opposite side, and **Cut preview** now uses the forecast's arriving orientation and projected consist.
- **Added Train end direction control for `+ Here` and all `Then couple` modes:**
  - Exposed the **Train end** (`Auto (nearest)`, `Front of train`, `Rear of train`) selector for **To nearest car** and **To a specific car** coupling modes as well as **Couple back** / **Couple to cut**.
  - `CouplingService` now plans posed zero-reversal couple orders respecting **Train end** (and scans both ends on `+ Here` when set to `Auto`), preventing Auto Engineer from turning the engine around to couple from the opposite end.
- **Fixed `+ Deliver` dynamically adapting to live consist changes:**
  - Occupied-track deliveries now always use live `ByDestinationTrack` post-coupling dropoff (never a frozen `ByCount` from queue time), `SendToFirstWaypoint` always refreshes cut end & `LocomotiveFrontEnd` on clear tracks too, skips uncoupling cleanly if 0 matching cars remain, and flips the cut end automatically if the train arrives reversed so it never tries to cut the locomotive/tender.
- **Fixed coupling when already sitting against the target car & 0 MPH speed lock:**
  - Proactively backs off 6 m before dispatching a coupling waypoint whenever the consist's open coupler is already within 3 m of the target car (preventing AE from refusing or stalling against handbraked cars).
  - Also detects AE stalls (`MaxSpeedMph == 0`) or `"Route to waypoint is blocked."` right against the target car, automatically restores the locomotive's previous max speed (or 35 mph), and performs the 6 m back-off-to-recouple; resuming a paused queue or adding a new waypoint also recovers if a prior stall left AE Waypoint max speed stuck at 0 mph.

### 0.9.7 (2026-12-31)
- **Smart `+ Deliver` on occupied destination tracks:**
  - When standing cars are already on the destination track (checked both at queue time and again right before dispatch), `+ Deliver` now measures the remaining open track length on the span and automatically **couples to the open standing car** (leaving standing air disconnected and handbrakes set) and performs a **post-coupling dropoff** so delivered cars spot cleanly against them instead of getting stuck short of the end of track.
  - If there isn't enough open room left on the track to get the delivered cars spotted (or the train can't route its delivery cut into the open end), `+ Deliver` warns at queue time, tags occupied tracks `[occupied]` in the picker, and **pauses with a clear error** at dispatch time showing open feet vs. needed feet (clicking **Retry** automatically unpauses and re-checks the track).
- **Choose ends on `+ Reconnect` / Couple Back / Couple to Cut:**
  - Added **Cut end** (`Auto (nearest)`, `Same end (where cut)`, `Opposite end (far end)`) and **Train end** (`Auto (nearest)`, `Front of train`, `Rear of train`) selectors both in the **`+ Reconnect`** modal and directly on the waypoint card, with reverse-start route planning fallback, single-car cut-end tracking, and live consist forecast / hover ghost updates.
  - Fixed the waypoint card's `Couple to` readout on queued Couple Back / Couple to Cut waypoints to show `"Last cut upon arrival"` / `"Referenced cut upon arrival"` instead of `"Failed to find car"`.
- **Cut all front / all rear cars:**
  - Added **`All front cars`** and **`All rear cars`** uncoupling modes (keeping locomotives, tenders, and cars on the opposite side coupled), quick **`Front`** and **`Rear`** buttons beside **`All`** on the By Count row, and one-click **`Cut all front cars here`** / **`Cut all rear cars here`** buttons in the **`+ Here`** modal, fully wired into cut previews, consist forecast, and `+ Reconnect`.

### 0.9.6 (2026-12-30)
- **Fixed nearby straight-line coupling on curved/switched & MU consists:**
  - `CouplingService.FindNearbyCouplingInStraightLine` now starts from `PosedWaypoint.CouplerMark` on the train's leading end (guaranteed outward along the track even when a long or MU consist spans curves and multiple switches, instead of a 3D chord that could point backward into the consist), samples every `2 m` so short cars aren't skipped, never accidentally matches a car inside the consist, and checks forward-facing switch branches ahead if the currently lined track ahead is empty.

### 0.9.5 (2026-12-30)
- **Coal before water on steam refueling:**
  - **`+ Refuel`** now lists **Coal before Water** within each town (nearest town first) and adds a one-click **`Add Coal + Water`** button for steam locomotives that queues the coal tower first and its paired nearby water spout second.
  - **`Quick Job`** automatically queues **Coal first, then Water** when a steam locomotive picks a coal tower with a water spout within 200 m.
  - Nearby-loader auto-detection on placed waypoints prefers coal over water when both spouts are at the same spot.

### 0.9.4 (2026-12-30)
- **Added `+ Here` (In-Place Actions at Current Position):**
  - New **`+ Here`** button in the quick-add bar (and **`Insert action here above`** in every waypoint's `⋯` menu) lets you queue actions right where the train currently stands — or where the previous step leaves it — without placing a track waypoint: **Cut / uncouple cars here**, **Run around cars here**, **Wait until loaded / unloaded here**, **Wait here**, **Enable MoW & work here**, or a **Blank action here** to combine any orders.
  - Configurable in-place steps (**Cut**, **Wait**, **Blank**) auto-expand and start paused when added at position #1 so you can choose cars/options before clicking **Start**, use clear **Front of train / Rear of train** cut labels, integrate with the consist forecast & ghost preview, and never send a movement waypoint to Auto Engineer.
- **Fixed `Adjust waypoint` and `Insert waypoint above` click-through & Escape:**
  - Choosing **Adjust waypoint** or **Insert waypoint above** from a waypoint's `⋯` dropdown now claims the menu click and waits until mouse release finishes before starting `TrackLocationPicker`, preventing the dropdown click from immediately dropping/moving a waypoint onto whatever track was behind the menu.
  - Removed the duplicate `Transient` Escape handler registration in `WaypointPicker` so Railroader's native `ModalInteractionManager` Escape stack cleanly cancels picking on `Esc` without stack corruption.
  - Fixed `WaypointPicker` chevron direction (stopped double-reversing `_carFootprints` after `DerivePlacement`'s built-in `FaceTowardTheFront`) so engine/tender arrows match the locomotive's actual forward direction.
  - `Adjust waypoint` now preserves `LocomotiveFrontEnd`, `MarkLocationString`, and `RequiredTurns`, clears stale errors, and immediately re-dispatches to Auto Engineer when adjusting active waypoint #1.
  - `Insert waypoint above` at position #1 now immediately dispatches the newly inserted waypoint to Auto Engineer when the queue is running.

- **Smarter turntable approach & alternate-lead rerouting:**
  - `TurntableRunner` now checks **both** starting directions (`Forward` and `!Forward`) when planning entry onto the bridge (previously `PosedWaypoint.Plan` only checked `Orders.Forward`, causing immediate failure when a car sat on the direct forward path and reversing out to a bypass was required).
  - Ranks **all** turntable leads (preferring unoccupied leads first, testing both near and deeper lead points), automatically falls back to an unposed **`Approaching`** step onto the lead when a direct posed bridge route through a busy yard can't be planned, and switches to alternate leads if the first lead is blocked instead of failing immediately.

- **Fixed `+ Deliver` & `+ Track` orientation on partially occupied tracks (e.g. Sylva Interchange):**
  - When standing cars occupy one end of an interchange or industry track, `PickFarEndTarget` now targets the deepest open spot (`4 m` clear of the nearest standing car) with `BodyToward` pointing back toward the **open entry switch** (testing both starting directions so the locomotive pushes the delivered cars in against the standing cut and stays on the open switch end instead of trapping itself behind them).

### 0.9.3 (2026-12-30)
- **Wait until loaded / unloaded reliability & configurable timeouts:**
  - Changed the default **Wait until loaded/unloaded/repaired stall timeout** to **Never (wait forever)** so trains never abort or leave early during slow industry loading (configurable `Never` or `2–24 game hrs` in **WQP Settings → Routing & Conductor**).
  - Restricted the **MoW / no-waybill grace time** (`Never` or `10–120 game min`, default `30 min`) so it *only* applies when no car still has an active uncompleted waybill at its destination — freight trains waiting on industry waybills will never leave early.
  - Added support for boxcars / non-`LoadSlots` freight cars spotted at industries when using **Wait until loaded / unloaded**.
- **Far-end track targeting for `+ Track`, `+ Deliver`, and `Quick Job`:**
  - Industry tracks added via **`+ Track`**, **`+ Deliver`**, and **`Quick Job`** now target the **far end** of the destination track span (computed via route distance, with dead-end bumper preference) instead of stopping in the middle of the track.
  - **`+ Deliver`** now plans posed waypoints placing the delivering cars all the way to the far end of the destination track with the locomotive toward the open end.
- **Deduplicated `+ Track` list & wider modal dropdowns:**
  - **`+ Track`** and **`Quick Job`** now enumerate enabled reachable physical tracks via `Industry.TrackDisplayables` grouped by `TrackSpan`, eliminating duplicate off-map Interchange contract entries (e.g. one clean `Sylva Interchange` instead of repeated `Sylva Interchange to <Customer>` rows).
  - Widened **`+ Track`** (`640 px`), **`+ Deliver`** (`620 px`), **`+ Pickup`** (`620 px`), **`Quick Job`** (`620 px`), **`+ Reconnect`** (`600 px`), and **Add Station** (`580 px`) modals with tighter field label widths so dropdown entries aren't clipped.
- **Fixed `Adjust waypoint` / `Insert waypoint` footprint preview & `Esc` cancel:**
  - `WaypointPicker` now draws the **full consist** (projected consist arriving at that waypoint when length forecast is enabled, or current coupled consist — not just locomotive & tender), respects the locomotive's actual arrival direction (`DeriveNaturalPose`), orients chevrons accurately on locomotives/tenders only, and preserves footprints across switches.
  - Registered `GameInput.EscapeHandler.Transient` while picking/adjusting a waypoint so pressing **`Esc`** cleanly cancels waypoint placement without opening the pause menu.

### 0.9.2 (2026-12-29)
- **Fixed clipped `+ Refuel` dropdown labels:** Widened the **Add refuel stop** modal (`480 → 580 px`), moved the **Locate** button to the bottom button row so the Loader dropdown gets the full width, and shortened loader labels (e.g. `Bryson Water (by coal, W) · 227 ft`) so distances and landmark hints are never cut off by the dropdown scrollbar.

### 0.9.1 (2026-12-29)
- **Fixed periodic UI flicker & closing menus:**
  - Stopped `WaypointWindow` from rebuilding when *other* locomotives update their queues in the background (while on the Queue tab).
  - Live waiting/charging status updates (`Charging air`, `Loading`, `Repairing`, `MoW`, `Boarding`, `Waiting for train`, etc.) now update in place via `UIPanelBuilder.Frequency.Periodic` instead of saving state and rebuilding the waypoint card every 1.5 s.
  - Added an open-dropdown guard that defers any incoming UI rebuild until open gear/dropdown menus close, so menus never snap shut while you're using them.
- **Disambiguated multi-loader towns in `+ Refuel` (e.g. Bryson water towers):** Loaders now include landmark and compass hints (such as `[by coal, west]` / `[by station, east]` / `[by turntable]` / track name) plus a **`Locate`** button right inside the `+ Refuel` modal to jump the camera straight to the selected loader.
- **Fixed `Flip arriving end` (and added `Flip body side`):** `Flip arriving end` now resolves the effective current orientation (including `PoseIndex` and `Nearest`), flips only the arriving end while preserving `BodyToward` and updating `LocomotiveFrontEnd`, restores `MarkLocationString`, immediately re-dispatches to Auto Engineer if active, and refreshes the footprint preview. Also added **`Flip body side`** right beside it in the waypoint `⋯` menu.
- **Added `Skip` to Queue view:** Added a **`Skip`** button right next to `Pause`/`Start` in the Queue header (plus **Skip current waypoint** in the header `⋯` menu and **Skip waypoint** in every waypoint card's `⋯` menu) so you can skip the active step and advance directly from the Queue view.

### 0.9.0 (2026-12-28)
- **Multi-Train Dispatching & Coordination:**
  - **Active Fleet / Dispatcher Overview tab (`Fleet (N)`):** Switch between **Queue** and **Fleet** at the top of the Waypoints window to see every active locomotive at once (priority tier, waypoint count, live AE status, trip ETA, `[Paused]` / `[Yielding]` / `[Waiting]` / `[STUCK]` / `[ERR]` badges) with inline **Open**, **Jump**, **Pause / Start**, and **Skip** controls.
  - **Priority-based WQP-to-WQP Auto-Meets:** Assign each locomotive a priority tier (**Express**, **Manifest**, or **Local / MoW**) from the `⋯` menu (preserved on Copy/Paste and saved routes). Lower-priority WQP trains automatically take passing sidings for oncoming higher-priority WQP trains on single track, then resume once clear.
  - **Train-to-train sync wait (`Until another loco finishes / clears`):** Hold at a waypoint until a chosen locomotive either finishes its queue or moves at least 250 m clear of the area — ideal for coordinating road trains and yard switchers.
  - **Stuck-train watchdog:** Automatically flags `[STUCK]` (with a notice and toast showing the AE planner reason) if a moving, non-waiting WQP locomotive sits at 0 mph for longer than the configured timeout (default 8 game minutes, adjustable in Settings).
- **Smarter Local Freight & Switching Workflows:**
  - **One-click `+ Pickup` (Ready-to-Pull Car Scanner):** Companion to `+ Deliver` that scans industry and interchange tracks for cars with completed or outbound waybills (filterable by status and target area), queues couple-and-pull stops nearest-first (single stop or **`Add All`**), with 1-click switching between Deliver and Pickup.
  - **Pre-flight queue validator:** Automatically flags amber `⚠` warnings on cards and in the header before you click **Start** — catches empty cuts, turntable steps with cars still coupled, missing cut/couple/sync targets, and low fuel (`<25%`) with no refuel stop queued.
  - **Full per-car hover & Locate ghost preview:** Hovering any waypoint card (or clicking its Locate button) draws every car of the projected train (locomotive, tender, and all cars in cyan with chevrons on engines/tenders) **plus** every cut left behind by earlier queued steps in warm amber, and lights turntable bridges/stalls.
  - **One-click `+ Reconnect` (no track click or car name needed):** Appears in the quick-add bar (and `⋯` menu) whenever earlier steps in the queue cut cars or the train has left a cut behind; picks which earlier step's cut to couple back to and routes directly to those cars on the optimal end.
  - **Actionable Completed History (`+ Add` & `Re-run all`):** Completed steps stay clickable under **Completed (N)** with a **`+ Add`** button per step and a **`Re-run all`** button that re-queues the full sequence in chronological order (preserving reconnect links).
  - **Berkshire & large-locomotive turntable fix:** Turntable length checks and bridge centering now measure actual outer wheel-to-wheel wheelbase (`WheelBoundsA` / `WheelBoundsB`) instead of overall coupler-to-coupler length, with up to 4 wheel-centered retries — allowing locomotives like the 101 ft Berkshire (`~93 ft` wheelbase) to turn cleanly on a 98 ft turntable.
  - **One-click Quick Job Builder (`Quick Job…`):** Build a complete repeating **Freight Shuttle (Load ↔ Unload)**, **Passenger Shuttle (Station A ↔ B)**, or **MoW Work Loop (Work ↔ Supply)** — with optional `<50%` conditional refuel stop — in one modal.
- **Usability & Quality-of-Life Polish:**
  - **Click card header to expand/collapse** and **color-coded action badges** (`[Couple]`, `[Cut]`, `[Wait]`, `[Refuel]`, `[Turn]`, `[Station]`, `[MoW]`, `[Run-Around]`) on collapsed cards.
  - **Undo / Redo (`↶` / `↷`)** for queue edits (depth 20 per locomotive, including **Delete all**).
  - **Shareable Route JSON (`Copy route as JSON` / `Import route from JSON…`):** Export any saved route to the clipboard and import shared routes in `RouteManagerWindow`.
  - **Flip arriving end:** Reverse which end of the train leads into a waypoint right from the card's `⋯` menu without re-picking on track.
  - **Total queue distance & rough ETA** in the pinned header, **Auto-dim/off headlights during extended waits** (opt-in setting), and independent Settings toggles for Consist Forecast strips, Picker Length Forecast, Priority Meets, and Stuck-Train Watchdog.

### 0.8.0 (2026-12-28)
- **Visual Consist Forecast & Future-Length Waypoint Picker:**
  - **Visual consist strip (`before → after`):** Waypoints with coupling, uncoupling, or run-around orders now display a compact color-coded silhouette strip right on the card (engines, tenders, boxcars, hoppers, tanks, flats, gondolas, coaches, cabooses colored by destination town; faded = left behind, amber underline = newly coupled, red arrow = problem, with a detailed hover tooltip listing every car from front to rear).
  - **Future-length waypoint picker:** While the Waypoints window is open, placing a new queued waypoint previews the locomotive's *projected* train length after earlier queued cuts and couplings instead of its current consist length.
- **Quick Waybill Delivery & Passenger Polish:**
  - **One-click `+ Deliver` (Waybill Delivery Planner):** Appears in the bottom quick-add bar (and header `⋯` menu) whenever the selected locomotive is hauling cars with active waybills. Groups waybills by destination track sorted nearest first (showing car count, distance, `[mid-train]` and `[dead-end]` badges), lets you add a single stop or **`Add All`** in one click, and automatically configures destination-track uncoupling and **Smart Dead-End Entrance**.
  - **Passenger station stops with platform track choice:** Added **Passenger stations** directly inside **`+ Track`** (with a `Type` filter for `All` / `Passenger stations` / `Industry & repair tracks`) and **`Add passenger station…`** in the header `⋯` menu. Multi-track stations offer **Shortest route**, **Main track**, or **Siding** selection (with automatic fallback if blocked), pull coaches onto the platform via beyond-platform routing, and automatically tick upcoming queued stations on coupled coaches when the train is not on a timetable.
  - **Wait until coaches are full:** New **Then wait** mode holds at a station until all coach seats fill (showing live `Boarding (X/Y seats)` status), departing early if nobody boards for 1 game hour or when an optional **`Or leave at (HH:MM)`** clock time is reached.

### 0.7.0 (2026-12-28)
- **Smart Switching Pack:**
  - **Automated Run-Around inside queues:** Add **Run around cars** (`Auto`, `Cars in front`, or `Cars behind`) via a waypoint's `⋯` `+ More` menu; pre-checks the track graph for a bypass siding or loop with clearance past both switches *before* cutting anything, cuts the cars, runs the locomotive around, couples to the far end, connects air, and releases handbrakes.
  - **Smart Dead-End Entrance:** Automatically enabled for dead-end tracks added via **`+ Track`** (and toggleable on any waypoint via `+ More`); pushes cars into dead-end spurs so the locomotive stays on the open end instead of trapping itself.
  - **Couple Back & Couple to Cut from Waypoint #N:** New coupling modes under **Then couple** remember the cars left behind by earlier uncoupling steps so later waypoints can return and re-couple cleanly — links automatically remap and survive saved routes and Copy/Paste.
  - **Back-Off-to-Recouple Recovery:** Automatically backs off 6 m and re-couples when Auto Engineer replies *"Already positioned at waypoint."* against an adjacent uncoupled car.
  - **Wait until train has N cars:** Hold a yard or work train until other locomotives add cars up to the target count (`1–60`), with live car-count status.
- **Automated Turntable Orders:**
  - Added **`+ Turn`** in the bottom quick-add bar (and **Add turntable…** in the header `⋯` menu) whenever unlocked turntables exist on the map (works on modded maps too).
  - Supports **Turn around (180°)**, **Park on Stall N** (with `[Occupied]` indicator), and **Leave on Lead …** — **Front first** or **Tender/Rear first** — with automatic bridge alignment, centering retries, and save/load resume mid-turn.

### 0.6.0 (2026-12-28)
- Added **Wait until train passes (meet / overtake)**: hold in a siding or yard until a chosen locomotive — or **any approaching/overtaking moving train** (AI, WQP, Conductor, or player-driven) — passes alongside and its entire consist (tail car included) clears by at least 120 m, with live distance and clearing progress.

### 0.5.1 (2026-12-28)
- Clicking the Waypoint Queue button in the **Engine Roster** now toggles the Waypoints window open and closed for that locomotive (and switches to that locomotive if the window is open on a different one).

### 0.5.0 (2026-12-28)
- **Usability Overhaul:**
  - **One-click entry points:** Added **Waypoint Queue** to every locomotive's right-click context menu and a queue button to every row in the **Engine Roster**.
  - **Progressive-disclosure waypoint cards:** Expanded cards now show only active/configured orders plus a clean **`+ Couple` / `+ Cut` / `+ Wait` / `+ Speed` / `+ Refuel` / `+ MoW` / `⋯`** action-chip bar instead of a wall of unused toggles (a **Classic expanded cards** option in Settings restores the old layout if desired).
  - **Pinned header & live Engineer status:** Header stays pinned while scrolling, displays live **AE Engineer status** (e.g. *"Waiting for switch"*, *"Waiting for signal"*) via periodic updates, and puts **Repeat**, **Loop…**, and **Smart ABS** toggles right up front.
  - **Pinned bottom quick-add & Copy/Paste bar:** Always-visible **`+ Track`** (upgraded with town + distance, sorted nearest-first), **`+ Refuel`** (nearest compatible water/coal/diesel loaders with threshold, no camera movement needed), **`Copy` / `Paste`** (2-click queue transfer between locomotives), and **`Routes`** shortcut.
  - **Plan before moving (optional):** Added **Plan before moving** in Settings so adding the first waypoint while the Waypoints window is open starts the queue paused until you click **Start**.

### 0.4.0 (2026-12-28)
- **MoW & Work-Train Automation:**
  - Added **Wait until loaded (freight / MoW)** and **Wait until unloaded (freight / MoW)** with live fill progress, 2-hour stall detection, and automatic 30-game-minute completion for MoW supply cars (or any car that does not receive a new waybill when finished).
  - Added **Wait until MoW work done**: waits while stopped MoW work cars clear/build/maintain track in their 250 m range, shows live work-car status on the card, advances automatically when `"No work in range"` is reported, and supports an optional **Continue if out of materials** toggle for automatic reload loops.
  - Added per-waypoint **MoW work cars** control (**Enable** / **Disable** coupled MoW work cars on arrival, plus optional **Maintain to Class 1–5**).
  - Added **Wait until repaired** on repair tracks with live repaired-car count and stall detection.
- **Queue Repeating, Route Chaining & Scheduling:**
  - Added **Repeat queue** toggle and **Loop & chain options…** in the Waypoints `⋯` menu (supports unlimited looping, **Max laps**, **Stop after HH:MM**, and **Then run route** chaining to automatically load and start another saved route when done, with anti-spin protection; saved routes also preserve loop/chain/signal settings).
  - Added **Until morning (company interchange hour)** and **Until tomorrow (00:00)** wait modes for daily schedules.
  - Added **Only refuel when** threshold (`Always`, `Below 75%`, `Below 50%`, `Below 25%`) so repeating queues only refuel when needed, and a **Max (track limit)** preset on **Change max speed**.
  - Updated **Skip wait** and completed waits/refuels to preserve configured waypoint settings across laps.
- **Smart ABS Signals:**
  - Added opt-in **Smart ABS signals** (per-locomotive toggle in the `⋯` menu + default setting in Mod Settings): when stopped 10 s at a red ABS interlocking signal, verifies that the interlocking, blocks ahead, and surrounding tracks are clear of other active/moving trains (with deterministic tie-breaking) and issues `PassSignal` at restricted speed. Does nothing in CTC mode.

### 0.3.2 (2026-12-28)
- Fixed Auto Engineer getting permanently stuck on *"Charging brake line"* when cars have 1–2 PSI of residual brake cylinder pressure trapped in the triple-valve Lap deadband at full brake-line pressure (which applies 0% braking force in `CarAirSystem` but prevented `AutoEngineer.StartMovement()` from ever releasing the independent brake).

### 0.3.1 (2026-12-27)
- Fix memory leaks: evict destination dropdown cache entries on waypoint removal and map unload, clear reroute tracking on map unload, and dispose the MapDidLoadEvent subscription and InputActionAsset on mod unload.

### 0.3.0 (2026-12-27)
- Added a **Key Bindings & Help** window accessible directly from the Waypoints window (`?` button in the header and Conductor banner, **Keys** button on the empty-queue and no-locomotive screens, and **Key bindings…** in the `⋯` menu).
- Displays all active Waypoint Queue Plus hotkeys with plain-English descriptions, lets you click any binding to rebind it in place (with conflict detection, a **Use legacy hotkey options** switch, and **Reset Key Bindings**), and lists built-in shortcuts and tips (orientation cycling, map pin clicks, Shift/Ctrl reorder and step modifiers, etc.).

### 0.2.2 (2026-12-20)
- Restore the locomotive's previous Auto Engineer speed limit if a refueling waypoint is stopped, deleted, skipped, paused, or replaced while refueling (instead of leaving it stuck at the 5 mph refueling speed).
- Avoid clamping a slowly rolling Manual-mode locomotive (`0.1–5 mph`) to a 5 mph waypoint speed limit when switching into Waypoint mode without an explicit speed.

### 0.2.1 (2026-12-20)
- **Switch-fight protection fixes:** Moved the `CanSetSwitchAtStep` check to a Postfix restricted to vanilla's switch-throwing radius (`<= 155 m`) so distant, stopped (`0 mph`), station-held, or signal-held trains never claim switches; stopped resetting the 90 s TTL on re-checks; and immediately release claims once the holder finishes/cancels its route or passes the switch.
- **Auto-enabling Waypoint mode:** Fixed `SetWaypointOrderPrefix` not switching the locomotive into `AutoEngineerMode.Waypoint` when setting a waypoint from Manual/Road/Yard mode (including from the Couple mod), which previously left waypoints queued on a stationary loco.
- **Queue state & pause reliability:**
  - `UpdateWaypoint`, `InsertWaypoint`, `ReorderWaypoint`, and `ReverseQueue` no longer promote a `null` `UnresolvedWaypoint` before Auto Engineer receives the order (fixing **Add industry track…** and early edits immediately completing without moving).
  - Pausing no longer persists empty paused states or leaves `UnresolvedWaypoint` set, and resuming switches back to Waypoint mode if needed.
  - Fixed `AddWaypoint` replace-mode `NullReferenceException`, `SkipWaypoint` cancelling waypoint #1 when skipping waypoint #2+, `ReverseQueue` sending waypoint #1 twice, and `ModStateManager` sending orders while paused or yielding to Conductor.
- **Conservative smart rerouting & accurate occupancy checks:**
  - Smart rerouting now requires at least a 10% and 120 m improvement, two consecutive agreeing checks, and at most 2 reroutes per waypoint; reroute/yield checks only run when WQP owns the active AE order (no longer hijacking `Runaround` or `Refuel`).
  - Post-reroute occupancy checks run on the tick after a reroute applies, exclude cars coupled to the target car, and check exact traversed distance intervals along segments instead of whole segments.
  - Planning errors (`AlertLevel.Error`, e.g. *"Route to waypoint is blocked."*) are no longer silenced after a reroute.
- **Conductor cooperation & misc fixes:** Fixed `ConductorMeetService` falling through into waypoint resolution on yield release and spotting trains at the siding midpoint instead of near the far clearance point; ensured `StartRouteForConductor` clears leftover AE waypoints and enables Waypoint mode; fixed empty-queue `Failed to GetLocoById` error logs on refuel completion and `WaypointPicker` consist-length/footprint calculation bugs.

### 0.2.0 (2026-12-16)
- Added Auto Engineer switch-fight protection. When two AE trains need opposite positions on the same switch, the first train to want it now keeps priority while it is still near: the other train waits (exactly as it would for an occupied switch) instead of both re-throwing the switch every tick and diverting the train in front of it. A claim releases when the claiming train drives clear (~170 m), despawns, or after a 90 s backstop (e.g. stopped on the points at a red signal); claims reset when a new map loads. Manual switch throws and CTC interlockings are unaffected.

### 0.1.6 (2026-12-16)
- Fixed route reversal counting: `StepDirection.Back` stays set on every segment of a reversed leg, which previously counted each segment while backing up as a separate reversal; reversals now count actual direction transitions only.
- Replaced missing collapse/expand glyph boxes (`▾`/`▸`) in the Waypoints window with crisp `-`/`+` buttons.

### 0.1.5 (2026-12-16)
- Queued waypoint track highlights now only draw when the Tab display (tags/route overlay) is turned on, matching vanilla Auto Engineer route overlays; they remain toggleable under **Waypoint Queue Plus Settings → Waypoint list** and the Waypoints `⋯` menu (**Show track markers**).

### 0.1.4 (2026-12-16)
- Increased the circumference and padding of the circular map waypoint pins (`82×82` circle around the numeral) for cleaner legibility on the Map.

### 0.1.3 (2026-12-16)
- Turned off the straight connecting order line on the Map by default (now an optional setting under **Waypoint Queue Plus Settings → Waypoint list**) and made the numbered circular map waypoint pins larger and easier to read across zoom levels.
- Added a direct **Settings** shortcut in the Waypoints window (both in the header `⋯` menu and on the empty-queue screen) in addition to **Company → Settings → Waypoint Queue Plus**.

### 0.1.2 (2026-12-16)
- Added numbered, color-coded waypoint markers (`1`, `2`, `3`…) and a live connecting order line (`Loco → 1 → 2 → …`) on the Map window for the currently selected locomotive. Click any map marker to jump the camera to that waypoint (with a description toast), or Shift-click to open and expand it in the Waypoints window. Toggleable in Settings and the Waypoints header menu.

### 0.1.1 (2026-12-16)
- Added a native-styled Waypoint Queue button directly to the right of the Stop/Clear Waypoint button in the bottom-left AE Waypoint HUD panel, with a live queued-waypoint count badge (and `C` indicator when managed by Conductor) and hover tooltip.

### 0.1.0 (2026-12-16)
- Initial release of Waypoint Queue Plus, forked from Waypoint Queue 2.2.2 (with 0.6.3 posed-waypoint turn fixes and automatic unnamed-waypoint descriptions).
- Added compact collapsible waypoint cards, active-queues locomotive switcher, in-world queued waypoint markers, route distance/ETA/reversal warnings, inline error recovery, consist cut preview, duplicate waypoint, reverse queue, save/append route modals, searchable industry track picker, and recent completed history.
- Added queue Pause/Resume, Hold after current, optional Stop-button pause mode, Smart detour auto-reroute, Uncouple by load status (Loaded / Empty / Completed waybills), and Wait until brake pipe charged.
- Added full two-way Conductor cooperation: Conductor status banner with Pause & Queue (auto-resume), freight yields to oncoming Conductor trains, Wait for Conductor train to pass, Start Conductor after waypoint, and `WaypointQueuePlusApi` for Conductor's meet look-ahead and custom layup/startup routes.
- Fixed `WaypointWindow` null-window rebuild spam, `RouteManagerWindow` null guard and case-insensitive search, and duplicate `CancelActiveOrders` calls.
