# `cxk`: what comes next
### CX Design Spec: Aurora Tejeda / CATX Systems

> **Status: PLAN.** The command-line tool as built is `devkit/CXEX.CLI`
> (Spectre.Console.Cli, about 4,100 lines, 25 commands); its architecture is in
> `CX_DEVKIT_DESIGN.md`. This document is what changes and why.

---

## 1. Where it stands

Good already: one tool replaced a pile of scripts; `verify-boot` reads the
serial console and returns PASS, FAIL or INCONCLUSIVE; `check-abi` and
`check-versions` run before every OS build; the build is deterministic.

What hurts:

| Problem | Effect |
|---|---|
| **A stale prebuilt.** `tools/cxk.exe` is gitignored and published by hand | It has been found days out of date; every DevKit change needs a manual republish, and forgetting it is a silent wrong answer until `check-abi` happens to notice |
| **A flat list of 25 commands** mixing compiler internals (`tokens`, `ast`, `sema`, `asm`) with daily work (`os build`) | Hard to find the right one; help text still says what each replaced years ago |
| **Loud output.** An OS build prints about 300 lines, four of which matter | Every session filters by hand; failures hide in the noise |
| **Text-only results** | Scripts, the CI container and agents scrape prose |
| **Sabotage by hand.** Every check must be seen to fail, done by editing a file, rebuilding, booting and undoing | Slow, easy to get wrong (undoing with `git checkout` has destroyed real fixes twice), and never re-run later |
| **x86-32 assumptions:** `dist/CXK_x86_32/`, `qemu-system-i386`, RSA `keygen` | All change with the move. The first two went in roadmap step 6d3b: `dist/CXK_x86_64/` and `qemu-system-x86_64` are the defaults, and `--arch x86_32` boots a retired image |
| **Nothing for the rig:** no way to write a USB stick, read a crash log, or symbolise an address | Real-hardware testing is manual |

## 2. How the others do it

- **Serenity:** `Meta/serenity.sh` wraps build, run, test, debug and GDB per
  target.
- **Rust's `cargo xtask`:** the project's own tool is built from source on
  every use, so it is never stale.
- **Fuchsia's `fx`:** one front door with subcommands (`fx build`, `fx test`,
  `fx log`, `fx symbolize`), and `fx doctor` to check the machine.
- **Zig:** `zig build test`, and a formatter and language server shipped with
  the compiler.

## 3. Changes

### 3.1 Never stale

`tools/cxk` becomes a small launcher that compares a hash of `devkit/` with
the hash the published binary was built from, and rebuilds it first if they
differ (the `cargo xtask` idea). The binary also prints the hash it was built
from in `--version`. The manual republish step and its failure mode disappear.

### 3.2 Grouped commands

Noun first, verb second:

| Group | Commands |
|---|---|
| `cxk os` | `build`, `run`, `verify`, `image`, `clean` |
| `cxk test` | `host`, `boot`, `diff` (in the container), `sabotage`, `fuzz`, `all` (`all` and `sabotage` built in 1.5d3, §3.4) |
| `cxk x` | `compile`, `check`, `fmt`, `test`, `lsp`; the internals (`tokens`, `ast`, `sema`, `asm`) under `cxk x debug` |
| `cxk xfil` | `gen`, `check` (the interface generator, `kernel/CX_SYSCALLS_IPC.md` §9) |
| `cxk key` | `gen` (Ed25519), `list`, `revoke`, `rotate` |
| `cxk sign`, `cxk inspect` | as now |
| `cxk check` | `abi`, `versions`, `xdata`, `all` |
| `cxk rig` | `usb` (write the image to a stick), `crashlog`, `symbolize` |
| `cxk doctor` | checks clang 23+, ld.lld, NASM, CMake, Ninja, QEMU, Docker, the keys, and that `cxk` matches the tree |
| `cxk ci` | runs `tools/ci` in the container, with `MSYS_NO_PATHCONV` set for you |

The old names stay as aliases for one release, then go.

### 3.3 Quiet by default, structured on request

- **Summary output by default:** each step on one line with its time; on
  failure, the first error and the path of the full log. The full log always
  goes to `build/logs/`. `--verbose` restores everything.
- **`--json` on every checking command** (`verify`, `check`, `test`, `inspect`):
  one result object, stable field names, so the container, scripts and agents
  read results instead of scraping them. First built: `verify-boot --json`
  (roadmap 1.5d1), the verdict and every self-test's result read from the
  kernel's `@ktest` lines; stdout carries the object alone, errors go to
  stderr.
- **One exit-code meaning everywhere:** 0 pass, 1 fail, 2 inconclusive, 3 the
  tool itself could not run.

### 3.4 Sabotage as a command

The rule that every check is seen to fail becomes a tool. **Built in 1.5d3**
(`devkit/CXEX.Tools/Sabotage.cs`, `TreeGuard.cs`; the command
`TestSabotageCommand.cs`):

- Each step records its sabotages in `tests/sabotage/<step>.sab`: the edits
  and the self-tests that must turn red.
- `cxk test sabotage <file>` first builds and boots the tree as it is (the
  baseline must pass, or nothing can be judged), then for each sabotage, or
  each group of them: applies the edits, runs `os build`, boots with
  `verify-boot --full --json`, restores, and judges by the `@ktest` results.
  `--all` runs every file, so a test that quietly stopped testing anything is
  caught later, not only on the day it was written. `--dry-run` applies and
  restores without building; `--only a,b` picks sabotages.
- **Verdicts:** CAUGHT (red at every test it named, and nothing red that no
  sabotage in the run named), GREEN (the boot passed: nothing covers it), RED
  ELSEWHERE (red, but not where it said, or also somewhere unexplained),
  INCONCLUSIVE, NOT APPLIED (an edit's text did not occur exactly once),
  BUILD FAILED (a failed build, or one that left an old image or kernel: never
  read as red). Exit 0 only if every sabotage was caught; 2 when the tool
  could not judge (baseline red, restore failed, the tree changed).
- **In the working tree, not a copy.** The plan was a scratch copy; but the
  build reads gitignored inputs (the signing keys, `tools/cxk.exe`, the CMake
  cache), and a copy either duplicates those or builds something else, and
  rebuilds from nothing each time. Instead each file is backed up once per
  run (two edits to one file restore the original), under
  `build/sabotage/backup/` with a manifest written before the file changes,
  so a run that dies is restored by the next one; each restore checks the
  file's hash, and the tree's state as git sees it is compared after every
  run. A write the system refuses (on Windows, while another process such as
  the code graph's indexer has the file mapped) is tried again, 50 times
  100 ms apart; a lock that stays fails that sabotage with the tree restored.
  A restore takes each file off the manifest before deleting its backup, so
  one that dies partway leaves a manifest naming only what is still out, and
  the next run finishes it. **Edit nothing in the tree while it runs**: the
  comparison stops it.

The file format, one block per sabotage; text between the markers is taken
exactly as written, with no escapes (C's `||`, `~` and `#` each broke a
hand-written matrix's delimiter):

```
# a comment
[sync-owner]
expect = x: sync: a mutex's word is its owner @ step 21
group = d2
edit = os/std/sync.xfxn
<<<
    if ((__atomic_load(&m.w) & ~FUTEX_WAITERS) != me) { return E_ACCESS_DENIED; }
===
    if (me == 0xFFFF_FFFF) { return E_ACCESS_DENIED; }
>>>
```

- `expect = <test>` names a self-test as the `@ktest` line does; `@ <text>`
  also requires one of its logged lines to contain the text (its step); a
  trailing `*` matches a prefix (`x: *` for the tests a stopped runner
  reports "not run"). At least one per sabotage.
- `expect = hang`: the sabotage removes a wakeup or a deadlock refusal, so
  being caught means the boot hangs (INCONCLUSIVE). Booted alone, never in a
  group.
- `expect = full @ <text>`: the sabotage breaks what only a full boot
  checks (the executive's banner, the shell's prompt, a grant refused after
  the executive started), which no self-test covers. Caught when every
  self-test passed and `verify-boot`'s reason contains the text; a missing
  banner or prompt is INCONCLUSIVE at the timeout, a refused grant a FAIL,
  and either counts. Booted alone, never in a group or narrowed, and it
  expects nothing else.
- `expect = headroom @ <text>` (limits2): the sabotage breaks a fixed
  limit's report, which no self-test reads (the figures go to serial only
  after the last x test). Caught when the boot passes and the headroom
  report (§3.4.2) on it fails with a summary containing the text, such as
  `missing: event ring` or `past: x tests 163 of 150` (each row of the
  summary names its own level, so the text can name any one). Booted alone
  and whole, never in a group or narrowed (a narrowed boot's missing figures
  are not measured), and it expects nothing else.
- `group = <g>`: shares one build and boot with the rest of the group. Only
  for sabotages that land in different tests (CLAUDE.md, efficiency 5).
- `boot = <args>`: more `verify-boot` arguments (`--cpu max`).
- `narrow = yes`: boot only the tests the run expects (below). A group's
  sabotages agree on it; a hang names no test and is never narrowed.
- `edit = <path>`, then `<<<`, the old text, `===`, the new, `>>>`: any
  number per sabotage, applied in order.

**Narrowed boots** (`narrow = yes`, or `--narrow` for every run; never with
`--all`). The command writes the run's expects, one a line (`*` for a
prefix), to `build/ktest.only`, which the build stages as
`/System/Config/ktest.only` (empty by default, and emptied after every run,
also by the next run if one died). The kernel (`kernel/ktest.h`) and the X
runner (`os/std/test.xfxn`) read it by the same rules, each held to them by
a self-test of its own, and report every other test `skip`:
`@ktest result i skip 0 name`, an end line `end passed total skipped`, and a
summary `all N passed, M skipped`. The kernel refuses a skip of a test the
list names, and with no X test named it never starts the runner (about
700 s saved). The X runner's own test is judged whenever the runner runs.
`verify-boot` fails any boot with a skip unless given `--narrowed`, so a
list left behind cannot pass a gate. Before its first run, each distinct
list is booted on the clean tree: it must pass, run every test the list
names, and run nothing else. What a narrowed run gives up is "and nowhere
else": a red at a test it did not run cannot be seen, so a step's own
sabotages may be narrowed while `--all` stays full. `tests/sabotage/narrow.sab`
sabotages the mechanism itself.

**Fast sabotages** (2.8c5d3a, Aurora, 2026-12-16: the clean boot before every
run, and a boot per sabotage of code a host test already covers, were the
longest waits for the shortest matrices; `SabotageHost.cs`):

- `expect = host: <name>`: judged by the kernel's host tests
  (`kernel/test/host`), no OS build and no boot: Ninja rebuilds
  `build/hosttest`, the runner runs every test under `-v` (`[run] name`,
  then `[ok]` or `[FAIL]`), and the results are judged by the same rules as
  a boot's. A test the process died in (a sanitizer report) is red; a
  failing exit with every test green (a leak at exit) is red elsewhere. An
  edit the host tests do not compile leaves the old executable: BUILD
  FAILED, never green. The whole suite runs in about a second, so a host
  run is never narrowed.
- `expect = dotnet: <full test name>` (a trailing `*` for a theory's
  cases): judged by `dotnet test` on the solution, read from its TRX file;
  no file is a failed build. `narrow = yes` passes the expects as
  `--filter FullyQualifiedName~...`, with a narrowed baseline as a boot's.
  This is how the DevKit's own checks get their sabotages.
- A sabotage is judged one way (its expects agree), and a group agrees on
  its judge. Host and dotnet sabotages take no `boot =`, hang, full or
  headroom.
- `speed = fast` or `slow`; host and dotnet sabotages are fast unless
  `slow`, boot ones slow unless `fast`. `--fast` runs only the fast ones
  (with `--all`, every file's), and refuses a file that has none.
- **A baseline that passed is not run again** on the same tree: the commit,
  the tree as git sees it (tracked changes and untracked files, the `.sab`
  files left out, since no build reads them), the judge, the test list, the
  boot and build arguments and the `cxk` itself (path, size, time) make the
  key, kept in `build/sabotage/baselines.json` (the newest 64). Only passes
  are kept. `--rebaseline` runs every baseline anyway.

Each baseline kind runs once per run, before the first run it judges.
A sabotage of the X compiler is judged by the container's Differential run,
still by hand. This is mutation testing aimed at the checks that matter
(`safety/CX_SAFETY.md` §4, item 4).

### 3.4.1 `cxk test all`

Built in 1.5d3 (`TestAllCommand.cs`): `os build --key test`, then
`verify-boot --full --json` plain and with `--cpu max`, then the headroom
report (§3.4.2) on the plain boot's serial log, then `dotnet test`
on the solution (the DevKit's tests, and the kernel host tests inside it,
read from its TRX file, not the console), then the container's Differential
run (HANDOFF's command, TRX again). One after another, never two at once.
Each step is PASS, FAIL or SKIPPED (docker missing, a toolchain missing,
`--skip`); a skip is never a pass. Summary: `build/test-all/summary.json`.
Exit 0 only when every step ran and passed, 1 when any failed, else 2.

### 3.4.2 `cxk test headroom` (limits2)

Each fixed limit's use against its size, so a step about to outgrow one
is told before it does (roadmap, "Limits before c5e3c"). `Headroom.cs`
reads two sources. The tree: the x tests against `XT_MAX`, the longest x
test name against `XT_NAME`, and the app with the most commands (with the
toolkit's `TK_CMD_STD`) against Settings' `SG_CROWS`, read by
`SourceLimits`, which `FixedLimitTests` shares. A boot (`--log <serial>`):
the `@ktest limit <name> <used> <size>` lines `ktest_limit` writes
(kernel/ktest.c), which `verify-boot --json` also carries as `limits`. The
kernel writes the x run's own two once the runner has ended (`x tests`,
`x run (ms)` against `XT_DEADLINE_MS`); the runner passes on what the
tests report with `test_limit` (`@xtest limit`, checked as a case's name
is) after the last test: `event ring`, the fullest ring of any client
process (`wm_client.peak`, `dsv_peak`), and what clients told their
server with `DS_OP_LIMIT`, such as `text arena: Settings` (the toolkit
tells it each time its arena grows, `tk_win_told`), and the server's
records of them against `DSV_LIMITS`. A boot's figure wins over the
tree's.

Near is 90% of the size and warns; past the size fails, and so does a
figure a whole boot left out (a limit nobody measures is the silent kind).
A narrowed boot's missing figures are "not measured". Exit 0, 1 past or
missing, 2 when the tree or log cannot be read. In `cxk test all` it is
the `headroom` step: SKIPPED with `--skip boot` unless the tree alone
fails it.

### 3.4.3 The x run in parts (limits3a)

The x run outgrew one boot's deadline (~2142 s of 2400 s at limits2), so
`verify-boot` splits it. With `--parts n` (default 2 on a plain x86-64
boot; 1, and only 1, with `--usb`, `--foreign-disk`, `--stress` or
`--arch x86_32`) it copies the image n times beside the log and writes into
each copy's crash area the part it is to run (`XCRL_KIND_XPART` at
`XCRL_XPART_LBA`, text `"<k> <n>"`, `CrashLog.ArmXPart`), boots all n at
once, and judges each as a narrowed boot. The kernel takes and clears the
record (`crashlog.c`, `xpart_take`), logs `x tests: part k of n`, and gives
the x runner `"<k>" "<n>"` as its arguments (`ktest_loader.c`). Each test
goes to the part whose tests' deadlines add up to least so far, the lowest
on a tie: a test's deadline is a fair guess at its cost (Settings' tests
300 s and more, most others 30 s), and plain round-robin put all seven
slow Settings tests in one part (1654 s against 479 s). The runner deals
them (`test.xfxn`, `test_in_part`) and runs its own; the kernel deals them
again from the deadlines on the case lines (`xt_deal`) and fails a run
that starts another part's test.
Every part runs every kernel self-test, and the runner's own test, and
each has the whole deadline.

`XParts.Merge` judges the n boots as one: each passed and named its part;
they named the same tests in the same order; each x test ran in exactly
one part (with `--narrowed`, at most one) and every other test in all of
them. Its `--json` is the parts' results together (an x test's from the
part it ran in), its reason ends "the x tests in n parts", and a part
that failed is named in it ("part 2 of 2: ..."), with any test its log shows
run in two parts too (a double run is a likely reason a part stopped;
the limits3a sabotage that gives no part first showed only a load failure
in one part). Each part's log is kept
(`<log>.part<k>.log` with `.log` dropped from `<log>` first), and the log
path gets them joined under a line each, so the headroom report reads
each limit's largest use: each part's run time against its own deadline.
A boot with no record (the rig, `cxk run`, `verify-crashlog`) runs every
x test. `cxk test all` and `cxk test sabotage` boot through `verify-boot`,
so in parts too.

### 3.5 Flakes and replay

- `cxk os verify --repeat 50` boots fifty times and reports the failure rate
  and the first failing log.
- `cxk os run --record` and `--replay` drive QEMU's whole-machine record and
  replay, so an intermittent failure (the install bug) can be caught once and
  replayed exactly.
- `cxk os run --gdb` starts QEMU paused with symbols loaded.

### 3.5.1 The stress boot (1.9f)

`cxk verify-boot --stress`: 8 CPUs (`-smp 8`) under QEMU's multi-threaded
TCG (`-accel tcg,thread=multi`), and no `-icount`, which would run them one
at a time. So the guest's CPUs really run at once, for the orderings one CPU
at a time never makes, and its clock is the host's. Two self-tests bound a
time by the virtual clock and measure the host instead
(`BootVerifier.StressNotJudged`); a stress boot names any of them that
fails, as not judged, and judges everything else as `verify-boot` does.
They are judged by every other boot. `hw diff --profile` sets its profile
beside another boot's (`hardware/CX_HW_REPORT.md` §8).

### 3.6 Machines

`--cpu` presets drive the CPU-feature tests (`kernel/CX_KERNEL_PLAN.md`
§2.3): `min` (baseline x86-64), `max`, and `rig`. QEMU's `Opteron_G5` model is
Piledriver, so `--machine rig` gives that CPU, 4 GB and AHCI, as close to the
real machine as QEMU gets.

### 3.7 The rig

- `cxk rig usb <disk>` writes the image to a USB stick, refusing any disk that
  holds a mounted volume or is larger than a set size, so the system disk
  cannot be overwritten by a typo.
- `cxk rig crashlog <disk>` reads the crash log saved on the stick
  (`kernel/CX_KERNEL_PLAN.md` §8) and `cxk rig symbolize` turns its addresses
  into function names and lines. **`crashlog` exists since roadmap step 4b**,
  and reads the stick itself as well as an image: `cxk rig disks` lists the
  disks (no elevation needed), `disk5` names one, and reading it needs an
  administrator prompt. Whole disks are opened read-only and read in whole
  sectors (`CXEX.Disk/RawDisk.cs`). `cxk rig bootlog <disk>` reads the system log a boot
  saves in the same CRASH partition (sector 64 on, kind 4, rewritten while the
  machine idles), for a machine with no serial port or framebuffer. `cxk rig hwreport <disk>` (1.8b) reads the
  hardware report the last boot saved there (sector 384, kind 6), which
  `cxk hw show` and `cxk hw diff` read too (`hardware/CX_HW_REPORT.md` §5). `cxk rig dump <disk> <out.img>` copies a
  disk's CXOS part, as far as its XBPT table reaches, into an image file for
  the other tools. `cxk verify-crashlog <image>`
  boots a copy twice, the first asked to panic (through a request record it
  writes into the CRASH partition), and requires the record on disk after the
  panic, then `/System/crash.log` recovered and the area cleared by the second
  boot. With `--usb xhci|ehci|ohci` (step 4c) the copy is a stick on that
  controller, the first boot leaves a READ half done before it panics, and
  the record must say the save reset the stick first. `cxk verify-boot` takes
  the same `--usb`, and `--foreign-disk`: a copy of the image under another
  XBPT disk id, with 8 MB of pattern after it, ahead of the image - a
  machine's own drive with CXOS on it already, BOOT, SYSTEM and CRASH
  included - which must come out of the boot
  byte-for-byte unchanged (the install guard, `CXK_AUTO_INSTALL`). It must
  also be seen: the kernel logs each disk it leaves read-only by size, and a
  boot that never names this one is INCONCLUSIVE, as is a disk that cannot be
  read back afterwards.
  `--screendump <file>` also writes the panic screen as a PPM, through QEMU's
  QMP, for `PanicScreenTests` to read. `cxk ksyms` turns a kernel ELF's function
  symbols into the C table a panic names its callers with (`kernel/diag/ksym.h`);
  the build runs it between its two links.

### 3.8 Later

- A build cache keyed by content, so a rebuild after a comment change does not
  rebuild the world.
- `cxk` running on CXOS itself, once X can build it: the self-hosting
  milestone for the tools, after the compiler's.

## 4. Order

| When | Work |
|---|---|
| Now | The launcher that is never stale; `--version` with the tree hash; `cxk doctor` |
| Phase 0 | Quiet output and `--json`; `cxk test sabotage` (done, 1.5d3); `--repeat`; `--record`/`--replay` |
| Phase 0.5 | x86-64 targets, `--cpu` and `--machine rig`, `cxk rig usb`, `crashlog`, `symbolize` |
| Phase 0.6 | `cxk xfil`; `cxk key` with Ed25519; the grouped commands |
| Later | `cxk x fmt`, `test`, `lsp`; the build cache; `cxk` on CXOS |
