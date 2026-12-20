# Display
### CX Design Spec: Aurora Tejeda / CATX Systems

> **Status: the server, layers and springs, and the trusted UI are built (2.3 to 2.6).** The display server, compositor, animations, trusted UI
> and the path to Vulkan. Compared against NT5, Haiku, Serenity, Redox and
> macOS.

---

## 1. Inherited

- **The kernel draws.** The `SYS_FB_*` syscalls fill rectangles, draw lines and draw
  text in the kernel, straight onto the screen; no back buffer
  (`kernel/drivers/video/fb.c`).
- **The resolution is fixed at boot** by the firmware (VBE or GOP).
- **The window code runs inside one program.** `os/std/gui.xfxn` has a layer
  compositor with damage rectangles, used by whichever program holds
  `GRANT_FRAMEBUFFER`; two such programs draw over each other. (Retired
  2026-11-18 with `cxos.xfxn`: the shell's `gui` starts displayd.)
- **One grant decides who reads the keyboard and mouse.** `SYS_INPUT_READ`,
  `SYS_INPUT_POLL` and `SYS_MOUSE_READ` need `GRANT_INPUT` (roadmap 1.7a): the
  shell holds it and hands it to the program of a foreground `run` line that
  reads its keys; a background process never holds it. Until the display
  server routes input to the focused window, whoever holds it reads every key.

## 2. How the others do it

| | Who draws | Where the window system runs | Lesson |
|---|---|---|---|
| NT5 | The kernel: GDI (`windows/core/ntgdi/gre`), USER (`windows/core/ntuser/kernel`) | Kernel (win32k) | Moved into the kernel for speed; became one of the largest sources of Windows kernel vulnerabilities. Vista added a user-mode compositor. The mirror driver (`drivers/video/ms/mirror`) carried remote desktop. |
| Haiku | The server, from drawing commands | app_server | Drivers split: a tiny kernel part and an accelerant loaded into the server (`src/add-ons/accelerants`). Server-side drawing makes the server a choke point. |
| Serenity | The client, into a shared buffer | WindowServer | `set_window_backing_store` passes the buffer once; then only `invalidate_rect` / `did_finish_painting`. `Compositor::compose` redraws damage into a back buffer and flips. Solid and see-through regions tracked separately. Server-drawn frames. A virtual screen backend. |
| Redox | The client | Orbital, user space | No display code in the kernel beyond a debug console; buffers shared through `FMAP`. |
| macOS | The client, into IOSurfaces | WindowServer | Not in the XNU tree. Apps can send layer trees the compositor animates. Screen recording needs permission. |

All of them converged on: apps draw into their own shared buffers, a
user-space compositor owns the screen, the kernel only manages hardware.

## 3. The kernel's part

- The screen's memory becomes a memory-object handle given to one holder, the
  display server. The `FB_OP` drawing calls stay for early boot and recovery
  and go in `TRANSITIONAL_CODE.md`.
- Keyboard and mouse become handles held only by the display server.
- The kernel can always take the screen back to show a panic.

**Built (2.3):** `SYS_SCREEN_OPEN` gives the screen, as a `KMEM_SCREEN`
memory object mapped write-combining, to one holder at a time
(`kernel/drivers/video/fb.c`). While it is held the kernel's console draws
into its RAM copy only; when the object's last reference goes, the screen
comes back and is repainted from the copy. `panic_begin` takes it back for
good.

**Built (2.4):** `SYS_INPUT_OPEN` gives the keyboard and the pointer together
as one handle, to one holder at a time, and that handle cannot be passed on
(`kernel/drivers/input/inputdev.c`). While it is held every key and movement
goes to it and the old calls refuse with `E_BUSY`; closing it gives them
back. Movements with the same buttons merge into the latest unread one. Key
releases are not reported yet.

## 4. The display server

- **Apps draw their own windows** into two or three buffers shared as sealable
  memory objects. An app **commits** a buffer with its changed rectangles; the
  server owns it until it hands it back, and the app cannot write to it
  meanwhile. That prevents tearing and pixels changing as they are composed;
  Wayland relies on apps following that rule, here the kernel enforces it.
- **Compositing** redraws only damage into a back buffer in RAM, then copies
  those regions to the screen. Reading video memory is slow, so it never
  composes on the screen. (`gui.xfxn`'s layer compositor was its start.)
- **Frame pacing:** the server tells an app when to draw the next frame through
  the wait queue. A 60 Hz timer paces frames until a driver reports vertical
  blank.
- **Renderer interface** with two back ends, software and Vulkan. Effects and
  animations work on both; only quality differs.
- **Server-drawn window frames.** A frozen app's window can still be moved and
  closed; the server pings each app and greys a window that stops answering.
  The title shows the verified signer.
- **Apps survive a compositor crash.** They hold their buffers and layers as
  handles; a restarted compositor takes them back.

**Built (2.4):** `os/std/wm.xfxn` (windows, stack, frames, focus, routing;
no system calls but the buffers' own, so it can be tested alone),
`os/std/dserver.xfxn` (the loop and the protocol), `os/std/window.xfxn` (the
client's side), `os/apps/displayd.xfxn`, `os/apps/wdemo.xfxn`.

- *Commit, enforced.* A client has two buffers. `SYS_MEM_LEND` makes a
  **lease** on a buffer that has no writable mapping: while the lease exists
  nobody can map the buffer writable, its maker included. A commit unmaps,
  lends, and moves the lease to the server by IPC; the server checks it is on
  that buffer (`SYS_MEM_LEASE_CHECK`), and closing it at the next commit hands
  the buffer back. Unlike a seal it ends, and the lease cannot be copied.
  A lease is on anonymous memory only.
- *Connecting.* A client is started by the server (`run +screen +spawn
  +endpoint +disk displayd [client...]`) and finds a badged send handle in slot
  3. There is no name service yet to find a server by.
- *Frames* are the server's: a title bar that drags, a close box, a colour for
  focus. The system's keys (every Super key, Alt+Tab, Alt+F4, Ctrl+Alt+F2,
  Super+Ctrl+Enter; `system/CX_TOOLKIT.md` §7) are the server's and no client
  sees them, pressed, held or let go.
- *Not answering.* A client with an event unread and no call waiting for two
  seconds goes grey and can still be moved; nothing ends it unasked. The
  server shows it so, and no client can
  fake or hide it (2.8c4a, as Serenity does): the window's content and its
  layers drawn grey and darker by the compositor (`ds_grey`, a layer's
  `grey`, set in `wm_emit`), the client's own pixels unchanged; the frame
  grey with " (Not responding)" after the title, which a long title gives
  way to; the busy pointer (an hourglass the server draws) over its
  content. All of it goes the moment the client waits for its events again
  (`wm_hung_set`). The *sheet* (2.8c4b, `wm_sheet_*`) asks the user: the
  server's own, across the top of the window's content, "<title> is not
  responding", the signer, **Wait** (the default) and **End it**. It comes
  up at a press on the content, at the close box or Alt+F4, or of itself
  once the hang has lasted another two seconds, on the client's topmost
  window; Wait asks again only a full period later. While it is up, the
  pointer over that window's content and every key while it has the focus
  are the server's (Tab or the arrows choose, Enter or Space answers, Esc
  waits). It goes the moment the client answers, so an app that answers
  first is never ended. One at a time; a client waiting on the user's
  consent is not hung at all. Not yet: the app's name in place of its
  title, a sheet wider than a narrow window shows.
- *Not built:* frame pacing beyond one frame event per commit, surviving a
  compositor crash, renderers other than software.

## 5. Transparency and effects

- Windows carry premultiplied alpha. Apps mark which regions are solid, so the
  compositor still skips hidden content under them.
- Frosted-glass blur is a compositor effect. **Effect tiers:** the software
  renderer does transparency, shadows and fades; the GPU renderer adds blur.
  Apps ask for an effect and it degrades cleanly.

## 6. Animation

- **Retained layers.** An app sends a tree of layers, each with a buffer,
  position, opacity, scale and transform, and animations on them. The
  compositor runs them every frame at its own priority, so a busy app still
  animates smoothly and scrolling needs no redraw.
- **Springs, retargetable mid-flight**, carrying velocity into the new target.
- **System animations** (open, close, minimise, workspace switch) in the
  server.
- **Reduce motion** enforced by the compositor for every app.
- X Visual's layout engine produces the layer tree.
- No damage means no composition: an idle screen costs no CPU.

**Built (2.5):** `os/std/scene.xfxn` holds the springs (Q16.16, semi-implicit
Euler at fixed 1 ms substeps, so the result depends on time and not on the
frame rate; a stall counts for 250 ms at most, and a spring still running at
10 s is put where it was going) and the retained tree (64 nodes, depth 4, 16
per client). `ds_layer` has a signed position, an opacity, a 2×2 matrix drawn
nearest-neighbour through its inverse, and a clip. A new target keeps the
velocity. A client asks through `win_layer_add`, `win_layer_set` and
`win_layer_free`; every number is checked in `wm_layer_set`, and a client's
layers are clipped to its own content box.

What input acts on changes at once; the springs only carry the picture. A
window's x, y and workspace are true from the moment they change, and a
closing window is a ghost: no client, no input, no focus, its buffers and
leases held until the fade ends, and reaped early when a slot or a node is
needed. With no spring active `wm_animate` does nothing at all.

Limits: a layer's buffer does not change (new pixels are a new layer); no
filtering; reduce motion is a flag (`displayd --reduce-motion`, Ctrl+R) and is
not saved anywhere until Settings exists; the USB keyboard is still polled, so
the server's loop wakes every 16 ms and composes nothing. Until the trusted UI
(step 6) the server holds Alt+Tab (next window, or back from minimised), Super+B
(minimise), Super+W (next workspace), Super+E (send the window on) and Super+R,
as it holds Ctrl+Alt+F2 (end the session). They were Ctrl+N, B, W, E, R and Q
until 2.8a2, which gave the Ctrl keys back to apps. The server also holds the
clipboard (2.8a2: `DS_OP_CLIP_SET`, `DS_OP_CLIP_GET`; who may use it, and
when: `system/CX_TOOLKIT.md` §9). `DS_OP_WAKE` (2.8b1) lets another thread
of a client answer its waiting call with `WM_EV_WAKE` (one, however many
are asked for before it is read): what a terminal's reader thread uses.

Resizing (2.8b2b): a window opened with `WM_F_RESIZE` can be resized
from a 12-pixel corner inside its content (`WM_GRIP`, after Haiku's resize
knob) and from its right and bottom edges, one direction each. The server
does not stretch anything. It sends the client `WM_EV_RESIZE` with the
content size asked for, held between `WM_SIZE_MIN_W` x `WM_SIZE_MIN_H`
(64 x 32) and `WM_DIM_MAX`. An ask the client has not read yet is
replaced by the newer one, so a long drag queues one event. The client
answers with `DS_OP_WINDOW_SIZE` and two new buffers of that size
(`win_resize`). The server then lets the old buffers and their leases go,
and shows nothing in the window until the client's next commit. A client
may also ask for a size of its own accord, whatever the flag says: the
flag is the user's grip alone (Aurora, 2026-12-13). The server composes at most one frame per `DSV_FRAME_MS`
(16 ms). Damage that arrives sooner waits for its frame, and the loop
wakes when that frame is due. Before this, every batch of input composed,
and a drag redrew its window several times a frame. Gaps: the grip is not
drawn, and the left and top edges do not resize.

A toolkit client sees a resize as `TK_EV_RESIZE`, after `tk_win_resize`
has given the server new buffers and laid the ui out again. The terminal
(2.8b2b2) fits as many cells as the window holds, at most 255 a side. It
cuts or pads lines without reflowing them, as xterm does, and rows lost
below the cursor take the top lines into the scrollback (`tm_resize`).
It sends the new size to the shell as a 16-byte `term_ctl` record on the
control pipe. The write never blocks: with no room the size is owed and
sent later. The shell drains the pipe at each prompt
(`io_term_ctl_read`), and `size` prints what it last heard. A text grid's
cells are on the heap, packed again when one grows, at most
`TK_CELLS_MAX` (131072) across a ui.

Ctrl+C (2.8b3) is not a byte of the input. It is the toolkit's copy, and
a text grid has nothing selected, so the terminal takes copy as the
interrupt (as Windows Terminal does with no selection; `tm_interrupt_ev`)
and sends a `TERM_CTL_INTERRUPT` record on the control pipe, owed as a
size is when the pipe is full (`te_interrupt`). With selection in a grid,
copy will need another key or the selection's state. The shell hears
it wherever it waits (`io_term_wait`: a queue on the pipe and the object
waited for, the object first, so keys typed before Ctrl+C are read before
it). At the prompt the line typed so far is dropped (`^C`). While the
shell waits for a line, it kills the line's job: each line the shell
waits for runs in a job of its own (`job_create`), so the programs it
started go too, as a Unix terminal signals the foreground process group
(Serenity's `Kernel/TTY/TTY.cpp`, `emit`). The shell reports
`interrupted`. Only the shell hears the pipe: a program the shell starts
on its input gets the slot with `HRIGHT_DUPLICATE` alone, enough to know
its input is a terminal's and to pass that on, not to read what the
terminal says. A program that wants Ctrl+C or the size for itself (an
editor) waits for a relay through the shell, not built.

The arrows, Home, End and Delete (2.8b3b) go to the program as an xterm
sends them in its normal cursor mode: `ESC [ A` to `D`, `ESC [ H`,
`ESC [ F`, `ESC [ 3 ~` (`tm_key`); with Ctrl or Alt they send nothing yet.
Shift with them still scrolls the view. A mirrored ui leaves a grid's
Left and Right as they are, as it does a text field's. `read_line` decodes
the sequences (`rl_key`: an Esc with no byte after it in the pipe is the
Esc key, which does nothing there; the terminal writes a sequence whole)
and the console's own codes for the same keys, edits the line anywhere in
it, and keeps the last 32 lines read from someone typing, a blank line or
a repeat of the last not kept. Up and Down bring them back; Down past the
newest gives back the line that was being typed. The history is each
program's own (as a readline's is), and the shell's `history` lists its
own. The screen is kept in step with backspaces and spaces alone, since
the terminal reads no escape sequences in output yet, so a line wider
than its row is not redrawn rightly when edited in the middle.

Clients are started with `GRANT_CONSOLE` alone, except the terminal,
`/System/Programs/terminal.xsex` by that path only, which is also given
`GRANT_SPAWN` and `GRANT_DISK` (as far as the server holds them) to start
the shell (`dsv_terminal`; until 2.8c settles the session's grants), and the
launcher, given `GRANT_DISK` to read the apps' manifests (2.8c2a, below).

**The default session** (2.8c1). The executive starts the console shell
with `--session` (`executive.c`), and the shell starts the session as its
`term` does: `run +screen +spawn +endpoint +disk displayd --session
/System/Programs/terminal.xsex` (`shell_session`). When displayd cannot
start, or ends (Ctrl+Alt+F2; closing its last window does not end it),
the shell says
`session: ended; the console shell takes over` and prompts on the console
as it always did. displayd's `--session` passes `--session` on to the
terminal (`dd_launch`); that terminal says on the console, once, when its
shell's prompt has come through it (`terminal: the session's shell
prompted`, `te_witness`), or that it has none. The console's writes reach
serial while displayd holds the screen and draw only into the console's own
copy (`fb.c`), so that line is the boot's witness: `cxk verify-boot --full`
wants it after `executive started` (the x tests start terminals before
it), and fails on the shell's `session: ended` or the terminal's `no
shell`. The console shell's own `cxk> ` no longer shows on a full boot.

**The launcher** (2.8c2a). Super pressed and let go with no other key or
button between (Windows' Start key) counts `wm.launcher_asked`; a key or a
click while it is down makes it a modifier (`wm_system_key`,
`wm_pointer`). The server answers each count once: it starts
`/System/Programs/launcher.xsex` if none is running, which it gives
`GRANT_DISK` beside the console, and otherwise sends the launcher's
windows their close box's event, ending one that has no window or does
not answer (`dsv_launcher_toggle`). The launcher (`apps/launcher.xfxn`) is
a search field over the apps that answer it, best first, as Serenity's
Assistant ranks its providers' results; apps are the first provider. An
app is a manifest, `/System/Apps/<name>.xomf` in X Data (`name`, `program`,
`icon`, `keywords`), as Serenity's `/res/apps/*.af`: most programs are the
shell's, so being in a folder does not make one an app. A manifest with an
unknown key, a value too long or a missing name or program is refused
whole; the build checks them (`cxk check-xdata`). The ranking
(`std/launch.xfxn ln_score`): the name's start, a later word of it, the
program's start, a keyword's, the name holding the query anywhere; equal
ranks by name, ASCII letters folded. Up and Down move the focus ring over
the rows while the keys stay in the field; Enter, or a click on a row,
sends `DS_OP_LAUNCH` with the app's program name and the launcher closes;
Esc closes it. The server takes `DS_OP_LAUNCH` from the launcher it started
on Super alone (`E_ACCESS_DENIED` for any other client, so an app cannot
start others behind the user's back), and for a name only: lowercase
letters, digits, `-` and `_`, never a path (`dsv_app_path`). `terminal` is
the system's copy; any other name is `/Shared/Programs/<name>.xuex`, started
as any client is. Not yet: pinned apps and recent files beneath, the other
providers (commands, settings, files), icons on the rows, names in the
user's language, closing when the launcher loses the focus.

**The taskbar** (2.8c2b). displayd `--session` starts
`/System/Programs/taskbar.xsex` after its clients (`dsv_taskbar_start`;
a session goes on without one), with the console grant alone. Its window
is a panel, `WM_F_PANEL`, which the server gives that taskbar and nobody
else (`E_ACCESS_DENIED`): no frame, at the screen's foot and its left,
asked to be the screen's width by `WM_EV_RESIZE` (so it opens
`WM_F_RESIZE` too), on every workspace without sliding with them, above
ordinary windows and below overlays (`wm_kind`), and pressed without
rising or taking the focus, so the focus stays where the user had it;
Alt+Tab and a closed window's focus never go to it (`wm_top_shown`). As
Serenity's WindowServer sends its Taskbar WM events, the server keeps the
window list as it last told it and, each turn, tells the taskbar
`WM_EV_WINDOWS` when it changes, one waiting however many changes come
before it reads (`dsv_list_settle`). The list (`DS_OP_WINDOW_LIST`, into
a page of the taskbar's: `ds_winlist`) is the ordinary windows on the
screen's workspace, the launcher's left out, oldest first by birth, not
slot (`wm_win.born`), each with its title and whether it is focused,
minimised or hung. A button's click sends `DS_OP_ACTIVATE`, as Windows'
taskbar acts: the focused window is minimised; any other comes back if
minimised, rises and takes the focus (`wm_activate`). The server takes it
only for a window the list it told holds, as that window (its birth), so a
slot used again since is not acted on in its stead; both requests are the
taskbar's alone. A session goes on with no window open, the desktop,
taskbar and launcher still there (Aurora, 2026-12-10; `ktest_display_session`);
only Ctrl+Alt+F2 ends it. Without `--session`, the taskbar keeps nothing
going: displayd ends when the last other client goes (`dsv_apps`). Its buttons keep one text each,
rewritten in place (`tk_rewrite_text`), so windows coming and going never
fill the toolkit's arena. Not yet: a program's windows grouped under one
button (Haiku's Deskbar), icons, a menu on the button, other workspaces'
windows, keeping windows from under the panel, restarting a taskbar that
ended.

**Always on top** (2.8c3a). The stack has four layers (`wm_layer`):
ordinary windows, the ones the user pinned always on top, the panel, then
overlays; the system's own stand above the user's pinned windows, as
roadmap 2.8c puts them. A window goes on top of its own layer when raised
or opened (`wm_z_put`), so nothing ordinary covers a pinned one, and a new
window opens beneath it, focused. Serenity keeps one list and moves its
always-on-top windows back to the front after every raise
(`WindowStack::move_always_on_top_windows_to_front`); a layer kept by the
insertion does the same in one place. Only the user pins: Super+Ctrl+T
(PowerToys' key) for the focused window, or the pin the server draws on
every frame left of the close box (`WM_ZONE_PIN`), lit while it is pinned.
No client but a platform-signed one can set it (Serenity's
`set_always_on_top` is any client's request). Let go, a window stays on top
of the ordinary ones. Only an ordinary window is pinned (`wm_pin`); a pinned
one is still minimised, activated and cycled like any other.

It is remembered per app (2.8c3b). An app is the program the server started
and the signer the kernel found on it (`dsv_identify`), never what the app
says of itself: a program moved, or signed again by another key, is another
app, so no app can stand in for one the user keeps on top. Pinning or
letting go of any of its windows is saved at once (`dsv_top_settle`) in
`on_top` of `/Shared/Config/apps.xuco`, the domain Settings' Apps page will
show (`settings_top_*`, written as every settings domain is: two slots and
a commit marker), and told to the app's other running copies; its windows
open pinned while it is kept so. Ten apps are remembered, the oldest put out
for an eleventh. A platform-signed app may offer "Always on top" for its own
windows (`DS_OP_ON_TOP`, `win_on_top`), as Task Manager does: the same pin,
remembered the same way; any other app is refused (`E_ACCESS_DENIED`). Not
yet: the frame's menu (there is no frame menu; the pin stands in for it),
and the Process Manager's own option, which waits for it to have a window.

**Settings, and an app's commands** (2.8c5a1). Settings is the system's
copy, `/System/Programs/settings.xsex` (source `apps/settings_app.xfxn`),
started with the disk grant: one window, a sidebar of pages beside the page
shown, as Windows' and macOS' are, the title naming the page
(`DS_OP_TITLE`, `win_title`, any client's for its own window). Super+,
(`WM_KEY_SETTINGS`, as Windows' Super+I and macOS' Cmd+,) opens it, and so
does the launcher. Every page and option is a command, and an app may list
its commands in an index beside its manifest, `/System/Apps/<name>.xoin`
(`program`, and `commands`: records of `command`, `name`, `keywords`),
refused whole as a manifest is and only for an app whose manifest loaded.
The launcher finds a command by its name and keywords, never by its
program nor on the empty query, and after an app it ties with; its row says
whose it is ("Security - Settings"). Chosen, it is `DS_OP_LAUNCH` with the
command in `arg`, which the server takes only as a name (`dsv_command_ok`:
lowercase letters, digits, `-` and `.`, not starting with `-`, so never an
option of the program's own, nor a path). An app is started `<name> --open
<command>`; but Settings runs once (`dsv_open`): asked again, from the
launcher or Super+,, the one running is restored, raised and focused, on
its workspace, and given a command it is sent `WM_EV_OPEN` and takes it
with `DS_OP_OPENED` (`win_opened`), the last asked winning. Its app and its
index are held to one list by a boot test (`st_window`). Not yet: the
commands' names in the user's language (an index is English, as a
manifest is), and other apps' indexes.

Security (2.8c5a2a) is read-only: the platform's key, named by Settings'
own signer (`SYS_PROCESS_SELF`, then `OBJINFO_PROCESS`: one of the system's
programs runs only as the platform's), and each key in `/System/KeyVault`
taken as the kernel takes it (a file of 1 to `KEYVAULT_MAX_KEY` bytes),
each named as `process_info.signer` names a signer: the first eight bytes of
the SHA-256 of the key, printed in four groups of four hex digits whose
first two are the title bar's (`std/keyvault.xfxn`, `std/sha256.xfxn`).
Each page has Copy, the toolkit's copy (Ctrl+C anywhere but a field): the
page's text, a line a label, onto the clipboard (`tk_win_copy_text`, a page
of text rather than a field's 256 bytes). A boot test reads the page back
that way, with a file the kernel's test loader puts in the vault for the X
tests' run and takes out after (`st_security`; an image ships an empty
vault).

About (2.8c5a2b) is read-only: the release and its name, the kernel and
the ABI it keeps, the processor as it names itself and how many run, the
memory the kernel manages and how much is free (`SYS_SYSTEM_QUERY`); then
each part of the system written by others with its licence, from
`/System/Licenses/index.tsv` (`std/licences.xfxn`), whose texts lie beside
it. The build stages the index and every text from
`os/config/licences.tsv`; a DevKit test (`LicenceIndexTests`) holds the
index to `THIRD-PARTY-NOTICES.md`: every path the notice ships has a row
with the notice's licence, every row a notice, every text there, and
everything under `vendor/` under a row. "Copy system info" (a button, and
the command `about.copy-info`, which the launcher finds) puts the facts on
the clipboard in one fixed English form for a report; the launcher's press
was its own, so opened from there it shows About with the button focused
and copies once Enter is pressed. An option's command shows the page it
is on (`about.x` on `page.about`), which the index's boot test holds.

Appearance (2.8c5b1), Settings' first page, is the look every client is
drawn in: the scale (100 to 200 %, a quarter a step; 400 % stays the
shell's `ui`), dark, high contrast, and the accent (2.8c5b2) (`CX_TOOLKIT.md` §8, §11). The look
is the server's. Settings asks for a change (`DS_OP_APPEARANCE`,
`win_appearance`: the scale in quarters and `WIN_LOOK_*`), which the
server takes from a platform-signed app alone; it saves it first
(`/Shared/Config/ui.xuco`, `theme`, `contrast` and `accent` beside `face` and
`scale`: a change it cannot save is refused and changes nothing), then
writes it into the page every client maps read-only (`WIN_UI_SLOT`:
version 2, the scale, the look, a count of changes) and tells every
client `WM_EV_LOOK`, one waiting at most. The toolkit takes it in
`tk_win_next` (`tk_win_relook`): dark and contrast at once, and a new
scale with every window kept its size in logical units (never less than
its tree asks; a panel keeps its width; resizable by the user or not),
then hands the app `TK_EV_LOOK`
(the terminal counts its cells again). A window opens in the look the page
says (`tk_win_open`; an app may force its own after, as the gallery's
Ctrl+D does). Settings' controls show what the server says, never what was
asked: a change refused (a build whose Settings is not the platform's)
leaves them as they were. Its commands change the look as its controls do
(`appearance.dark`, `.contrast`, `.larger`, `.smaller`, and
`appearance.accent.<name>` for each accent), with Haiku's
Revert (the look Settings found when it started) and Defaults (100 %,
light, contrast off, blue); one that starts Settings is applied once its window
is open. The accent (2.8c5b2) is one of six, blue, teal, green, purple,
pink and orange, carried in the look's bits 4-7 (`WIN_LOOK_ACCENT`; one
there is none of is refused, `win_look_ok`) and saved by its name; high
contrast keeps its own yellow whatever the accent. Not yet: the server's own frames and title
bars in the look, and the face from Settings (the shell's `ui` alone, from
the server's next start).

Keyboard and Pointer (2.8c5d1) are the server's too, as the look is: it
repeats keys and moves the pointer for every client. A key held down
types again after a delay and then at a rate (`wm_key_in`,
`wm_repeat_tick`; the keyboard's own repeats are dropped, so a USB
keyboard, which repeats nothing, and a PS/2 one, at its own pace, both
follow the user), as Haiku's input_server does
(`KeyboardInputDevice::_ControlThread`); another key pressed, or a
modifier, stops it; modifiers and the locks never repeat; a server that
falls behind sends one repeat a tick, not a burst. The pointer moves by
the mouse's movement (`input_event.dx`, `dy`) at a speed of 50 to 200 %,
the part of a pixel left over kept for the next movement
(`dsv_pointer_in`); left-handed, the first two buttons are swapped.
Settings asks for a change (`DS_OP_INPUT`, `win_input_ask`; asking what
the server has is anybody's, changing it a platform-signed app's alone),
which the server saves first (`/Shared/Config/input.xuco`: `repeat`,
`repeat_delay`, `repeat_rate`, `pointer_speed`, `buttons`) and applies at
once. The pages offer four delays (250 to 1000 ms), four rates (10 to 40
a second) and five speeds, each with Revert and Defaults for its own
part; the commands are `keyboard.repeat`, `.faster`, `.slower` and
`pointer.faster`, `.slower`, `.left-handed`.

Which character a key types is the keyboard layout's (2.8c5d3b), a file
of `/System/Keyboard` (`us.xkkb`; X Data: a name, then each key as
`[usage, unshifted, with Shift]`) that the kernel reads and checks whole
before it is in force (`drivers/input/keylayout.c`); none is compiled in,
so the kernel reads the US one at boot, and the keys that are the same on
every keyboard (Enter, Esc, Backspace, Tab, Space, the arrows, the locks)
are `keymap.c`'s. `input.xuco`'s `layout` names the user's; the display
server asks the kernel for it when it starts (`SYS_KEYBOARD_LAYOUT`, a
platform-signed program's alone, as Serenity's `sys$setkeymap` is the
superuser's), and when the kernel refuses names the layout the kernel has.
Caps Lock turns a key over when its two characters are a letter and its
capital, so a layout's own letters (ä, ö) follow it; Ctrl with a letter is
its control code in the old key buffer by the letter typed, or by the
key's place on a layout with none.

A key may have a third character, `[usage, unshifted, with Shift, with
AltGr]` (2.8c5d3c1). A layout with any third level makes the right Alt
key AltGr: it reports `KEYMOD_ALTGR`, not `KEYMOD_ALT`, and chooses that
level whether Shift or Caps Lock is on, as Haiku's and Serenity's keymaps
have it; a key with nothing there types nothing. On a layout with none
(US) the right Alt key is Alt. Since AltGr is not one of the four a
shortcut is made of (`KEYMOD_HELD`), AltGr+Q's @ on a German keyboard is
text to the toolkit and never Alt+Q's mnemonic; Ctrl with AltGr and
Delete is still the attention combination. The second layout is
`de.xkkb`, German QWERTZ (DIN 2137 T1: ß, ü, ö, ä, AltGr's @, €, µ, {, [,
], }, \\, ~, |, ², ³; ^, ´ and ` type themselves, dead keys being later).
The layout changes while the session runs (2.8c5d3c2): `DS_OP_INPUT`
carries a layout's name (its `title`, "" for none other) with the rest,
and the server asks the kernel first, so a layout the kernel refuses (no
such file, or one it does not take whole) changes nothing; then it saves
it, and if it cannot, puts the kernel's back. The reply names the
layout in force. Settings' Keyboard page has a radio for each layout
in `/System/Keyboard` (at most eight), by its file's `name` or its own
name (a list made the page too slow to draw in QEMU); the one chosen is in force at once, for every program, and Revert and
Defaults (the US layout) put it back with the rest of the page.

The time zone, the hours and the hardware clock are the server's as well
(2.8c5e3b1, `system/CX_TIME.md`): `DS_OP_TIME` asks or changes them,
the zone's name in `ds_req.arg` and back in `ds_rep.text`, both
`DS_TEXT_LEN` (48) bytes; Settings' Date & Time page asks. The reply also
says the hours the zone's region shows, and the local time now; flags 2
sets the clock to a local date and time (2.8c5e3b2), which the server
turns into UTC in its zone and gives the kernel (`CLOCK_OP_SET`).

A client may tell the server how much of a fixed limit of its own it uses
(limits2): `DS_OP_LIMIT`, the name in `ds_req.arg`, the use in `w` and the
size in `h`. The server keeps the most each name was seen to use, for up
to `DSV_LIMITS` (8) names, and counts those it refuses; it also keeps the
fullest event ring of each client process (`wm_client.peak`, `dsv_peak`).
The toolkit tells it its text arena, as `text arena: <title>`, each time
the arena grows, once a frame is done (`tk_win_told`): never between a
window's start and its first wait, where a client painting its first frame
already comes near looking hung (`WM_HANG_MS`); one more call there sent
the launcher's close and keys to the hang's sheet. The x tests report all of it to the kernel after their last test,
for `cxk test headroom` (`devkit/CX_CXK_PLAN.md` §3.4.2).

The system's keys (2.8c5d2a) are the server's too, and the user's to
move: Settings (Super+,), minimise (Super+B), the next workspace
(Super+W), the window to it (Super+E), reduce motion (Super+R) and always
on top (Super+Ctrl+T), each a combination held with Super (`wm.bind`,
`wm_system_key`). Super stays the system's whatever is bound (roadmap
2.8, Keybinds; Aurora, 2026-12-15), so no app's key ever moves with these
and the toolkit's reserved list (`tk_key_reserved`) never depends on the
user's settings; Super alone, Alt+Tab, Alt+F4 and the fixed three stay
where they are. Settings asks for a whole set (`DS_OP_KEYS`,
`win_keys_ask`; asking is anybody's, the rest a platform-signed app's
alone), taken whole or refused whole as the store takes it
(`settings_keys_ok`): two actions on one combination `E_ALREADY_EXISTS`,
a fixed key (Super+Ctrl+Enter, Ctrl+Alt+Delete) `E_ACCESS_DENIED`, a key
no combination may end in (Esc among them; `settings_key_word`)
`E_INVALID_ARGS`; saved first (`/Shared/Config/keys.xuco`, one line an
action, `minimise = "Super+B"`), and a file holding a set the store does
not take is left aside whole for the defaults. To move a key the user
presses its button on the Keyboard page and then the new combination:
Settings asks the server for the next combination pressed with Super
(`WIN_KEYS_CAPTURE`), which goes to Settings' focused window as a key
instead of doing what it does, once; only while a window of the client
that asked has the focus (another focused, the keys do what they do),
and gone with that client. Esc keeps the old one; Keyboard's Revert and
Defaults put the keys back with the rest of the page; the line under them
says why a set was refused. The system's screen puts them back as
they were made (K, below): a set bound so that the user cannot reach
Settings is undone where nothing bound can be in the way.

Apps' own commands (2.8c5d2b) are the user's to move too, from Settings'
Shortcuts page (its own page: on the Keyboard page the table made that page
too slow to draw in QEMU; Aurora, 2026-12-15). An app's index (`/System/Apps/<name>.xoin`, std/launch.xfxn) may say
each command's keys (`key = "Ctrl+D"`); an index with two commands on one
key, or keys an app's command may not have, is refused whole, and an
xtest holds the gallery's index to the commands the gallery makes. The
user's keys for an app are a whole set, every command the index names and
the toolkit's six, kept by the server in `/Shared/Config/commands-<program>.xuco`
(`commands = [["dark", "Ctrl+J"], ...]`, keys "" for none;
`settings_cmds_*`): taken whole or refused whole as the store takes it
(`settings_cmds_ok`: two on one `E_ALREADY_EXISTS`; Super, Alt+Tab,
Alt+F4, Ctrl+Alt+F2 or Ctrl+Alt+Delete `E_ACCESS_DENIED`, as
`tk_key_reserved`, which an xtest holds equal key by key; one that types,
neither Ctrl nor Alt held and not F1 to F12, `E_INVALID_ARGS`), and a
file holding a set the store does not take is left aside: the app keeps
its own. Settings asks for and sets an app's set (`DS_OP_COMMANDS`, the
set in a memory object, `win_cmds_ask`; asking is anybody's, setting a
platform-signed app's alone; `E_NOT_FOUND` with no domain, as on a
virtual screen until a test names one). The server reads the set as it
starts the app, by its program's last name, and gives it to the app in
a memory object (`WIN_CMDS_SLOT`, `dsv_cmds_mem`), which the toolkit
takes (toolkit §7): **an app takes its new keys the next time it
starts**, as the page says. The page lists the apps with an index; the
one chosen has a row for each of its commands and the toolkit's own,
with the keys it has; a row chosen and Change keys (or Enter on the row)
pressed, the next key pressed is taken whole (`tk_grab`), Settings' own
Ctrl+C included: Esc keeps the old keys, Backspace leaves the command
none, anything else is its, the whole set asked of the server. Revert
puts back each app's set as Settings found it, Defaults gives every app
its own keys (an empty set).

## 7. Input and trusted UI


- Input goes only to the focused window. Global hotkeys need a capability.
- A key combination no app can intercept opens a screen only the system draws;
  consent prompts use it and nothing can draw over it.
- Screen capture, full screen and overlays each need a capability.

**Built (2.4):** keys go to the focused window only; the pointer goes to the
window under it, or for as long as a button is down to the one the press
landed in. A press raises and focuses.

**Built (2.6):**

- *The combination.* Ctrl+Alt+Del is recognised in the kernel's two keyboard
  decoders (PS/2, USB), because above them a key is an ASCII-like code and the
  combination cannot be seen. It travels as `INPUT_EVENT_ATTENTION`, a flag
  beside the input ring and delivered ahead of it, so a keyboard flood or a
  server that has stopped reading cannot lose it. It goes only to the holder
  of the input handle, and is never a key. Since ABI 40 that handle needs the
  screen's grant (`+screen`) as well as the keyboard's: every foreground
  program has the keyboard's, and before this the first to ask after the
  display server ended took the combination with the handle.
- *The system's screen.* While it is up the compositor's stack holds that one
  surface and nothing else: no client layer exists to draw over it, keys and
  the pointer reach only the server, and a press in progress is ended first so
  no client is left holding a button. It lists the programs running; a number
  ends one, Esc goes back. K puts the system's keys back as they were made
  (2.8c5d2a), and kept, and the screen says so.
- *Consent.* `DS_OP_CONSENT` asks for one capability and is answered when the
  user has, on the same screen, naming the asker's signer. It does not take
  keys for its first 500 ms, counted from the first clock tick it is up for,
  so a key already on its way answers nothing. A refusal is kept for the life
  of the client, one ask per client is outstanding, and the rest wait in
  order. The combination does not take a question down. Waiting on the user is
  not counted as hanging.
- *Capabilities,* per client and asked for at the moment of use:
  `WM_CAP_CAPTURE` (`DS_OP_CAPTURE`, into the caller's memory, composing first
  so that stale pixels of the system's screen cannot be read, and refused while
  that screen is up) and `WM_CAP_OVERLAY` (`WM_F_OVERLAY`: above ordinary
  windows, never focused, never pressed, not in the Alt+Tab order). A red mark
  is on the screen for two seconds after any capture, and it is in the frame
  captured.
- *The signer,* from the kernel (`process_info.trust` and `.signer`, the first
  eight bytes of the SHA-256 of the key that actually verified the image), in
  the title bar before the client's own title and in its own colour:
  `[System]`, `[Publisher xxxxxxxx]`, `[Unknown xxxxxxxx]`, `[Unsigned]`. A
  long title cannot push it away. A `--dev` build reports what it found, not
  the platform trust it admits an unsigned image at.
- *Not built,* and why: global hotkeys and full screen, because neither feature
  exists to guard; publishers' names, because there are no publishers (the
  fingerprint stands in). Whoever holds the input handle receives the
  combination: that it is the real server rests on who is given `GRANT_INPUT`,
  which this step does not change.

## 8. Drivers and the GPU path

1. The firmware-set framebuffer (works on the rig today through the W5000's
   video BIOS).
2. **Bochs display** (QEMU std VGA): runtime resolution changes through I/O
   ports; Serenity has a reference.
3. **virtio-gpu 2D:** explicit flush, real frame timing.
4. **Venus over virtio-gpu:** Vulkan passed to the host GPU, so the guest
   driver mostly serialises calls. Mesa's Venus driver is MIT-licensed: a Port.
   Needs threads, futex, `mmap`, TLS and a C runtime.
5. **Native AMD** for the W5000 (GCN 1.0), much later.

**Built (2.7a), the Bochs display:** the first driver in a process
(`os/std/bochsdrv.xfxn`; `run +driver bochs [<width> <height> [16|32]]`). It
holds the PCI function as a handle and writes the mode registers through BAR 2
(no I/O ports: the device shows them there too), reading them back, since the
device clamps a mode without saying so. It sets modes and does not draw: the
pixels stay the kernel's to hand out (section 3), so the driver then tells the
kernel the new geometry with `SYS_SCREEN_MODE`, and puts the old mode back in
the registers if the kernel refuses. The kernel takes the driver's word for
the layout and checks only that drawing to it is safe (the whole mode inside
the BAR the screen is in), then maps the screen and its copy at the new size,
clears, and lays the console out again; the panic screen follows because it
reads the same geometry. XNU's framebuffers tell the kernel console the same
way (`IOFramebuffer::setupForCurrentConfig`, `setConsoleInfo`), and Haiku's
call `frame_buffer_update`.

*Not built:* a mode change while a display server holds the screen (it is
`E_BUSY`: end `displayd`, set the mode, start it again; the server reads the
screen's size when it opens it); modes from the monitor's EDID; scaling and
several monitors; the driver as a service the supervisor starts and binds
(`kernel/CX_DRIVERS.md` section 3), which waits for the class contracts.

**Built (2.8c5c1), the mode at the next boot:** on the BIOS path the mode is
the loader's, set by VBE in real mode, so a mode the user chooses is stored
for it and shows from the next boot (Aurora, 2026-12-14: no mode change at
once, on any device). The loader lists every mode the firmware offers that
the kernel can draw, one entry per size, into CXBI (version 3, at most 64),
and before its own preference list tries the size the **boot mode record**
asks for: one sector, the first of a raw `BOOTCFG` partition beside the crash
area (`abi/cxk_boot.h` `struct cxk_boot_mode`), since the loader has no
filesystem. `SYS_BOOT_MODE` reads the list and the record (anyone) and stores
or keeps a mode (platform-signed programs); the shell's `display` uses it.

A new mode is **on trial for one boot**: stored as TRIAL, marked TRYING by
the kernel as the boot that set it starts (`kernel/drivers/video/bootmode.c`),
and KEPT only if kept during that boot, which is when the user can see it. A
boot that finds it still TRYING (nobody kept it: the screen may have shown
nothing), or a TRIAL the loader could not set, puts back the mode kept
before. This is Android's and ChromeOS's boot counting applied to a mode, in
place of Haiku's and Serenity's few seconds to keep a mode set at once
(`ScreenWindow::_Apply`, `MonitorSettingsWidget::apply_settings`), which
cannot work when the mode changes only across a reboot. Storing the mode the
boot is in needs no trial; 0 x 0 hands the choice back to the loader.
**Built (2.8c5c2), choosing and keeping it:** Settings' Display page says
this screen's mode, lists every mode the firmware offers with the one stored
chosen, and stores the row the user chooses; "Let the computer choose" stores
0 x 0. Keep is on only during a trial. A session whose boot is a trial asks:
the display server, once the session's first ordinary window is up, opens
Settings on `page.display`, and Settings, opened on that command during a
trial, gives Keep the focus, so Enter keeps the mode (from the sidebar it
does not: there the user is going through the pages). Keep and the default
are buttons only, as Appearance's Revert and Defaults are. The kernel logs
each store and keep (`BOOTMODE`). In the X tests' run the record is put as a
trial's boot leaves it, and back after (`ktest_loader.c` `xt_trial_put`), so
`st_display` reads the page during a trial and keeps it by Enter.
`cxk verify-bootmode` boots a copy four times: a trial set, asked about and
kept by Enter on the guest's keyboard (QMP `send-key`); another, asked
about and unkept, gone back to the kept one; one the firmware does not
offer, never set and undone.
*Not built:* the UEFI path (GOP modes, the same record).

**Vulkan is the only GPU API.** OpenGL, if needed, through Zink. Shaders from
the X Graphics Language compiled to SPIR-V. **Explicit sync from day one:**
fences are waitable handles and buffers move with explicit fences.

Drivers follow Haiku's split: a tiny kernel part, the rest in user space
(`kernel/CX_DRIVERS.md`).

### virtio-gpu 2D (built, step 2.7b)

`os/std/virtio.xfxn` is virtio over PCI: the capabilities that say where the
registers are (read through `SYS_DEVICE_CONFIG`), the start-up handshake, the
split virtqueue. `os/std/virtiogpu.xfxn` is the display on top of it. It has
no framebuffer: the pixels are the driver's own DMA memory, handed to the
device as a resource's backing, and nothing shows until the driver sends a
transfer and a flush for the rectangle that changed. So `ds_present` is the
hook: on a `ds_screen` with a `gpu`, each damaged rectangle it has written is
then sent (`vgpu_update`).

Decisions:

- **Polled.** A virtio PCI device interrupts by MSI-X only and the kernel
  offers MSI only, so one command at a time, and the driver looks at the used
  ring. It suits a device that answers at once. A device that speaks first
  (the network, input) has to settle interrupts.
- **The driver lives in the display server** (`displayd --virtio-gpu`, with
  `+driver`), as a library. The server already owns the screen; a driver
  process between them would be an IPC round trip per rectangle for no
  boundary that protects anything today.
- **The screen is not the kernel's.** `SYS_SCREEN_OPEN` and
  `SYS_SCREEN_MODE` are not used, and the kernel cannot draw on this display.
  The console stays on what the firmware set up, and **a panic shows there and
  on the serial line, never here**: the virtio display freezes on its last
  frame. On a machine whose only display is a virtio-gpu with no VGA side
  there is no panic screen at all. `virtio-vga` would give one (a reset returns
  it to VGA), and is not built.
- **The backing is the compositor's back buffer** (`ds_comp_on`): the device
  reads it only when told to, so a half-composed frame is never seen and a
  second full screen is not needed. `displayd` holds three full screens: 25 MiB
  at 1920 x 1080, which is why the image's `memory_quota_mib` went from 16 to
  its limit, 64, at this step. 16 MiB stopped it at 1280 x 800 with a fourth.
- **Memory in runs.** `SYS_DMA_ALLOC` gives at most 4 MiB at once, so the
  backing is several runs, attached as several entries and mapped next to each
  other by `MMAP_HINT` in one span of addresses (a run that lands elsewhere is
  an error). Up to 16 runs, 64 MiB.
- **The device's word is checked**: a display's size before anything is
  allocated from it, replies only at fixed places in the driver's own page,
  and after a timeout or an answer to the wrong chain the queue is not trusted
  again.

Verification boots attach `virtio-gpu-pci` beside the VGA. `run +driver
virtgpu [show [<seconds>] | test]` runs it by hand. Not tested: anything on
real hardware, a device that changes the display's size. Not built: the cursor
queue, more than one scanout, EDID, 3D.


## 9. Fixed now because they are painful later

Logical coordinates with a scale factor (Serenity `MultiScaleBitmaps`);
fractional scaling; one 32-bit pixel format with alpha in the protocol,
converted only when written to the screen; sRGB declared, leaving room for
HDR; monitor IDs in the protocol from the start; presentation timestamps;
accessibility structure in the protocol.

## 10. Testing

A virtual screen backend runs the server without hardware; frames compare
against saved reference images in the Linux CI.

**Built (2.3):** `ds_screen_virtual` in `os/std/display.xfxn` is that
backend, in both formats. The boot's X tests compose a fixed scene onto it
and check pixels worked out by hand, then the whole frame's FNV-1a
fingerprint (the "reference image"; a deliberate change prints the new one
to pin). The same test checks that only the damage is written.

## 11. Order

After kernel Phase 1 steps 1–3:

1. The screen as a memory object; input as handles; panic takeover.
2. Server with the software renderer, back buffer, damage, virtual screen.
3. Windows: commit and hand-back, frames, focus, input, transparency.
4. Layer trees, springs, system animations, reduce motion.
5. Trusted UI.
6. Bochs (built, 2.7a), then virtio-gpu 2D; monitors and scaling.
7. After x86-64: Venus and the Vulkan back end; blur.
8. Native AMD.
