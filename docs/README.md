# CXOS documentation (x86-64 line)

This branch, `x86_64-DEV`, is where CXOS is going: x86-64 first, then
everything in the roadmap. Its documents start fresh from the design reviews of
2026-10-16. The documents of the x86-32 line are kept, frozen, in
[`x86_32/`](x86_32/README.md); they describe the inherited code until each area
is reworked, and their content is ported here as needed.

Start with the roadmap. To work on the code, start with [`DEVELOPING.md`](../DEVELOPING.md).

## Planning: `planning/`

| Document | Covers |
|---|---|
| [CX_ROADMAP.md](planning/CX_ROADMAP.md) | The plan: principles, phases, every decision and why |
| [HARDENING_PLAN.md](planning/HARDENING_PLAN.md) | The response to the 2026-10-01 reviews (carried over, still live) |
| [VERSIONING_AND_RELEASE.md](planning/VERSIONING_AND_RELEASE.md) | `versions.json` and how a release is cut (carried over, still live) |
| [TRANSITIONAL_CODE.md](planning/TRANSITIONAL_CODE.md) | Code on its way somewhere (carried over, still live) |

## Hardware: `hardware/`

| Document | Covers |
|---|---|
| [CX_TARGET_HARDWARE.md](hardware/CX_TARGET_HARDWARE.md) | The test rig, and what it decides |
| [CX_HW_REPORT.md](hardware/CX_HW_REPORT.md) | The hardware report: what each machine told CXK, in a form two can be compared by |

## Kernel: `kernel/`

| Document | Covers |
|---|---|
| [CX_KERNEL_PLAN.md](kernel/CX_KERNEL_PLAN.md) | The kernel base, objects and handles, processes and threads, waiting, IPC, scheduling |
| [CX_SYSCALLS_IPC.md](kernel/CX_SYSCALLS_IPC.md) | Syscalls, calling convention, ABI rules, errors, the system page, `.xfil`, IPC messages |
| [CX_DRIVERS.md](kernel/CX_DRIVERS.md) | The device tree, matching, user-space drivers, device classes |
| [CX_LOCK_ORDER.md](kernel/CX_LOCK_ORDER.md) | Every spinlock's rank, the order read off a boot, the checker |
| [CX_PHYS_MEMORY.md](kernel/CX_PHYS_MEMORY.md) | Reaching a frame by its physical address, the checker, poisoned free pages, the allocation paths |
| [CX_SMP.md](kernel/CX_SMP.md) | The other CPUs: which the MADT lists, starting each by its APIC ID, its own tables, parked |
| [CX_BUILD.md](kernel/CX_BUILD.md) | How the kernel is compiled: each flag and why, the self-test that checks them, ordering against hardware and other CPUs at -O2 |
| [CX_PERFORMANCE.md](kernel/CX_PERFORMANCE.md) | Boot and test time: measured in guest time, where it stands, what comes next |

## Boot: `boot/`

| Document | Covers |
|---|---|
| [CX_BOOT.md](boot/CX_BOOT.md) | One loader for BIOS and UEFI that starts a 64-bit kernel |

## Safety: `safety/`

| Document | Covers |
|---|---|
| [CX_SAFETY.md](safety/CX_SAFETY.md) | How correctness is established: property tests, fuzzing, TLA+, CBMC, verified crypto, the assurance register |

## Security: `security/`

| Document | Covers |
|---|---|
| [CX_SECURITY.md](security/CX_SECURITY.md) | What is protected, from whom, the layers that do it, the gaps on the rig, the order |
| [CX_RANDOM.md](security/CX_RANDOM.md) | The kernel's random numbers: sources and their credit, Fortuna pools, ChaCha20 output, no fallback seed |

## System: `system/`

| Document | Covers |
|---|---|
| [CX_DISPLAY.md](system/CX_DISPLAY.md) | The display server, compositor, animations, trusted UI, GPU path |
| [CX_AUDIO.md](system/CX_AUDIO.md) | The audio graph, timing, drivers, privacy |
| [CX_NETWORK.md](system/CX_NETWORK.md) | The network stack as a user-space service, per-app permission, connect by name, TLS |
| [CX_FONTS.md](system/CX_FONTS.md) | Published fonts only, standard character sets, the console font, the GUI fonts |
| [CX_TOOLKIT.md](system/CX_TOOLKIT.md) | The client toolkit: retained widget tree in logical units, layout, damage, focus, theme tokens; the reference survey; 2.8a's sub-steps |
| [CX_TIME.md](system/CX_TIME.md) | The time of day: the tz database compiled to a file per zone, XTZ, UTC to local time in the X library, how it is held to zic |
| [CX_ICONS.md](system/CX_ICONS.md) | IBM Carbon for the UI's symbols (chosen 2026-11-25), CXOS's own drawing, one icon format the OS reads, file-type icons from a template |
| [CX_SYSTEM_MONITOR.md](system/CX_SYSTEM_MONITOR.md) | The Process Manager's performance tab: CPU, memory, sensors, disks, network; each item toggled; read-only sensors behind narrow grants; SMBIOS first |
| [CX_ACCESSIBILITY.md](system/CX_ACCESSIBILITY.md) | The accessibility tree as the widget tree, tested in boots; assistive technology as its own grant; compositor zoom, filters and flash damping; the speech engine (open) |
| [CX_FILESYSTEM.md](system/CX_FILESYSTEM.md) | The layout, the VFS layer, CXFS v3, foreign filesystems in user space, one cache |

## Language and formats

| Document | Covers |
|---|---|
| [language/CX_X_PLAN.md](language/CX_X_PLAN.md) | What X needs next, in order |
| [language/CX_X_CODEGEN.md](language/CX_X_CODEGEN.md) | The X compiler's code: register allocation and the simple optimisations, in both compilers at once (design) |
| [../devkit/CXEX.Lang/IR/IR.md](../devkit/CXEX.Lang/IR/IR.md) | The typed IR: types, instructions, and the language rules the lowering decides |
| [formats/CX_FILE_TYPES.md](formats/CX_FILE_TYPES.md) | File types: what changes from the x86-32 scheme |

## DevKit: `devkit/`

| Document | Covers |
|---|---|
| [CX_CXK_PLAN.md](devkit/CX_CXK_PLAN.md) | `cxk` next: never stale, grouped commands, quiet and JSON output, sabotage as a command, the rig |
| [CX_DEVKIT_DESIGN.md](devkit/CX_DEVKIT_DESIGN.md) | DevKit architecture (carried over) |
| [index.md](devkit/index.md) | Home of the DevKit API reference, built with DocFX |

## Reviews: `reviews/`

External reviews, kept as written. Their findings are tracked in the hardening
plan.

| Review | |
|---|---|
| [2026-10-01/KERNEL_SECURITY_REVIEW.md](reviews/2026-10-01/KERNEL_SECURITY_REVIEW.md) | Kernel security |
| [2026-10-01/KERNEL_ENGINEERING_REVIEW.md](reviews/2026-10-01/KERNEL_ENGINEERING_REVIEW.md) | Kernel engineering |
| [2026-10-01/DEVKIT_SECURITY_REVIEW.md](reviews/2026-10-01/DEVKIT_SECURITY_REVIEW.md) | DevKit security |
| [2026-10-01/DEVKIT_ENGINEERING_REVIEW.md](reviews/2026-10-01/DEVKIT_ENGINEERING_REVIEW.md) | DevKit engineering |
| [2026-10-09/PLATFORM_SECURITY_REVIEW.md](reviews/2026-10-09/PLATFORM_SECURITY_REVIEW.md) | Platform security |
