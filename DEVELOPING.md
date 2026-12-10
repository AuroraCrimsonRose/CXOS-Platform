# Developing CXOS

One page to get from a clean machine to a change that is built, booted and
tested, with links to the document that owns each topic. Read the
[README](README.md) first for what CXOS is and where it stands.

CXOS is source-available, not open source: read [LICENSE.md](LICENSE.md)
before you build on it. The operating system is PolyForm Noncommercial; the
DevKit and tooling are MIT. Each file's `SPDX-License-Identifier` decides.

## 1. Set up

Install, on Windows or Linux:

- **clang 23+ and ld.lld** (18 to 22 do not work for `x86_64-elf`);
- **CMake and Ninja**; **NASM**; **QEMU**; the **.NET 10 SDK**.

No GCC, MSVC or NMake is used anywhere. `tools/ci/Dockerfile` pins a
toolchain known to work.

Then build the DevKit's command-line tool, `cxk`, and put it in `tools/`
(the exact `dotnet publish` line is in the README's *Building* section).
`tools/cxk.exe` is not in git; republish it whenever anything under
`devkit/` or `abi/` changes. `cxk check-abi` tells you when it is stale.

Make a signing key for test builds, once:

```
cxk keygen tools/test
```

Key files (`*.xksk`, `*.xusk`, `*.pfx`, `*.pem`, Secure Boot keys) never go
in git.

## 2. Build and boot

```
cxk os build --key test          # signed, as a release is; the usual build
cxk os build --dev               # runs unsigned programs; never ship it
cxk verify-boot dist/CXK_x86_64/images/cxk_x86_64.img --full -t 300
```

`verify-boot` exits 0 PASS, 1 FAIL, 2 INCONCLUSIVE. `--full` also requires
the executive's banner and the default session's witness from ring 3: the
terminal's line that its shell prompted (`docs/system/CX_DISPLAY.md` §6,
the default session). The serial
log is next to the image (`<img>.serial.log`); `--json` gives every test's
result and guest time. The README's command table lists the other boots
(`--smp 1`, `--cpu max`, Hyper-V, USB, crash logs).

**Check the build ran** before trusting a boot: `build/kernel.elf` must be
newer than the source you changed.

## 3. Where things are

| Path | What |
|---|---|
| `kernel/` | CXK, the kernel, in C and NASM. `ktest*.c` are its boot self-tests |
| `boot/` | The BIOS boot chain (NASM) |
| `abi/` | The interface between kernel and userland. `kernel.xfil` is the source; `cxk_abi.h` is generated |
| `os/apps/` | X programs: the shell, `displayd`, drivers in ring 3, `xtest` (the ring-3 test runner) |
| `os/std/` | X's standard library |
| `os/xc/` | The X compiler written in X |
| `os/executive/` | The first user process (C) |
| `os/config/`, `os/services/` | Kernel configuration and supervised services, in X Data |
| `devkit/` | The C# toolchain: the reference X compiler, packaging, signing, `cxk`, and the host tests |
| `tests/sabotage/` | Each step's sabotage matrix (§6) |
| `tools/cmake/` | The build; `tools/ci/` the Linux container |
| `docs/` | Design documents, indexed by [`docs/README.md`](docs/README.md) |

The design documents most people need first:

| To work on | Read |
|---|---|
| The kernel's structure and plan | [`kernel/CX_KERNEL_PLAN.md`](docs/kernel/CX_KERNEL_PLAN.md) |
| How the kernel is compiled, and ordering rules | [`kernel/CX_BUILD.md`](docs/kernel/CX_BUILD.md) |
| Syscalls and IPC | [`kernel/CX_SYSCALLS_IPC.md`](docs/kernel/CX_SYSCALLS_IPC.md) |
| Locks and SMP | [`kernel/CX_LOCK_ORDER.md`](docs/kernel/CX_LOCK_ORDER.md), [`kernel/CX_SMP.md`](docs/kernel/CX_SMP.md) |
| Drivers | [`kernel/CX_DRIVERS.md`](docs/kernel/CX_DRIVERS.md) |
| The display server and toolkit | [`system/CX_DISPLAY.md`](docs/system/CX_DISPLAY.md), [`system/CX_TOOLKIT.md`](docs/system/CX_TOOLKIT.md) |
| The X language and its compilers | [`language/CX_X_PLAN.md`](docs/language/CX_X_PLAN.md) |
| `cxk` and the sabotage tool | [`devkit/CX_CXK_PLAN.md`](docs/devkit/CX_CXK_PLAN.md) |
| How correctness is checked | [`safety/CX_SAFETY.md`](docs/safety/CX_SAFETY.md) |
| Boot and test time | [`kernel/CX_PERFORMANCE.md`](docs/kernel/CX_PERFORMANCE.md) |
| What is being built, in what order | [`planning/CX_ROADMAP.md`](docs/planning/CX_ROADMAP.md) |

Before inventing a design, look at how an established system solved it. The
design documents cite HaikuOS, XNU and SerenityOS by file.

## 4. Testing

| What | How |
|---|---|
| Kernel self-tests | Run on every boot of a test build; `verify-boot` judges them |
| Ring-3 tests | `test_run` lines in `os/apps/xtest.xfxn`, run by `--full` boots |
| Host tests (C# and the kernel's C under ASan/UBSan) | `dotnet test devkit/CXEX.slnx -c Release` |
| Differential tests (`os/xc` against the C# compiler) | Need an ELF host: they skip on Windows with a reason. Run them in the CI container (`tools/ci/build.sh`; on Windows set `MSYS_NO_PATHCONV=1` before any `docker` call) |
| Everything, one summary | `cxk test all` (about 30 minutes) |
| A step's sabotages | `cxk test sabotage tests/sabotage/<step>.sab --dry-run`, then without `--dry-run` |

**A kernel change is not done until a boot shows `self-tests: all N passed`.**

**Iterating on a few tests:** a full boot is about three minutes. Put test
names in `build/ktest.only`, one per line (`*` at the end for a prefix), and
boot with `verify-boot --narrowed`: every other test reports `skip`. Empty
the file again afterwards; a boot with skips fails without `--narrowed`.
The rules are in `CX_CXK_PLAN.md` §3.4.

## 5. Common changes

**A kernel self-test.** Write `static int test_x(void)` returning nonzero
for pass, and add a `KT("what it shows", test_x())` line to the list in
`kernel/ktest.c` (or the `ktest_*.c` file for its area). The name is the
test's identity: sabotage files and `ktest.only` refer to it.
Failure and race paths use the hooks in `kernel/diag/testhook.h`:
`fault_arm` and a sweep for "every allocation fails cleanly",
`live_take`/`live_diff` for "leaves nothing behind", `race_arm` at a named
`race_point` for an ordering. A test that creates threads waits for them to
be reaped (`hk_settle`) before it returns.

**A ring-3 test.** Add `test_run("what it shows", fn, deadline_ms)` to
`os/apps/xtest.xfxn` (its tests live there and in the `*_tests.xfxn` files
it imports). The runner reports it as `x: what it shows`, the name sabotage
files and `ktest.only` use. The deadline is guest time.

**A syscall or other ABI change.** Edit `abi/kernel.xfil` (never
`cxk_abi.h`), run `cxk abi generate`, republish `cxk`, and change every user
in the same commit. `cxk check-abi` must pass. The procedure is
`CX_SYSCALLS_IPC.md` §9.5.

**An X program.** Add `os/apps/<name>.xfxn`, a `cx_x_program(...)` line and
a `--stage` line for it in `tools/cmake/CMakeLists.txt`. X programs rebuild
whenever their source changes.

**A port to `os/xc`.** The C# compiler is the reference while `os/xc` matches
it. A port gets a Differential test (`ProgramDiffHarness.Compare`) holding it
to the matching `cxk` dump command, and the self-hosting fixed point must
stay identical.

**A version number.** `versions.json` decides every version. To add a place
a version is written, add a `checks` entry; `cxk check-versions` enforces it.

**A third-party file.** Under `vendor/`, unmodified, with a row in
`THIRD-PARTY-NOTICES.md`. Check its licence before writing code against it.

## 6. The verification standard

**A test that passes tells you nothing until you have seen it fail.** Every
new check is paired with a sabotage: a small edit that breaks what the check
protects. The build must go red in exactly the covering tests.

Sabotages are written into the step's `tests/sabotage/<step>.sab` file
(format: `CX_CXK_PLAN.md` §3.4) and run by `cxk test sabotage`. It backs up
each file, applies the edit, rebuilds, boots, judges, and restores, checking
the tree is unchanged. **Edit nothing in the tree while it runs.** Dry-run a
new file first: a sabotage whose text no longer matches is reported, not
silently skipped.

- A sabotage that fails to go red is a result: first check that it applied,
  then record what the gap means.
- A test of a policy function is not a test that its caller applies it.
- Undo a hand-made sabotage with the tool that made it, or from a copy of
  the file. `git checkout <file>` also throws away real work.
- Don't skip, weaken or delete a test to get green. A test whose subject was
  removed is replaced by the rule it protected, and the replacement is seen
  to fail.

`CX_BUILD.md` §5 has the -O2 traps for sabotage writers.

## 7. Branches and commits

- `x86_64-DEV` is the default branch, where all work happens.
- `x86_64-RELEASE` takes releases only, merged from DEV by pull request.
- `x86_32_DEV` and `x86_32_RELEASE` are the retired 32-bit line, kept for
  reference.
- GitHub Actions is not used; CI is the container, run by hand.
- Backwards compatibility is not a constraint: change a format or interface
  and update every user in the same commit.
- Build output (`build/`, `dist/`, `bin/`, `obj/`, generated docs) and key
  material never go in a commit.
- `docs/reviews/` and `docs/x86_32/` are records: they stay as written.
  Track a review's findings in the plans.
