# CXOS: boot and test time

How long a test boot takes, how that is measured, where the time goes, and
what is planned to bring it down. The compiler settings behind the numbers
are in [`CX_BUILD.md`](CX_BUILD.md); the plan is roadmap step 2.8a′4b.

## 1. How time is measured

**Guest time, not host time.** Every verification boot runs QEMU with
`-icount` (`BootVerifier.cs`), so the guest's clock advances by instructions
executed, not by the host's wall clock. A number measured this way is the
same on any host and from run to run, which is what makes it comparable
across commits. It is not wall time: a boot of 1125 s of guest time takes
about three minutes on the development host.

The stress boot (1.9f, `--smp 8`) has no `-icount`: its eight CPUs run as
host threads, so its times measure the host and decide nothing about cost
(`CX_SMP.md` §4a). The self-tests that bound a time are named and not judged
there.

**Per test.** Each self-test reports one `@ktest` line with its guest
milliseconds, and each ring-3 test the same through the X test runner.
`cxk verify-boot <img> --full --json` collects them; summing the `ms` field
gives the boot's total, its X tests (names starting `x: `) and its kernel
tests.

**Deadlines.** Each ring-3 test has its own guest-time limit, the third
argument of `test_run` in `os/apps/xtest.xfxn` (the gallery's 300 s, back
down from 450 s). `cxk verify-boot -t <seconds>` is the host-time
limit on the whole boot.

## 2. Where it stands

One full test boot (4 CPUs, `--full`), guest seconds:

| When | Total | X tests | Kernel tests | What changed |
|---|---|---|---|---|
| 2026-11-26, before | 3913 | | | Gallery alone 324 s |
| RSA remainder | 1727 | 1050 | 676 | Knuth's Algorithm D, a word a step, in place of bit-serial reduction |
| `-O2` | 1122 | 764 | 358 | The kernel had been at clang's -O0; signature checks were 270 s of the boot, SHA-256 about 40 s a megabyte. Gallery 200 s |
| Boot pages poisoned | 1125 | | | Test builds fill free memory once at boot (`CX_PHYS_MEMORY.md` §3) |
| One verification a launch | 1092 | 744 | 348 | `keyvault_trust_of` verified each image twice (once for integrity, again to find the signer); `cxex_verify_signer` answers both |
| SHA-256 unrolled | 1084 | 739 | 344 | Signature checks measured first: 35.6 s, 28.7 s of it SHA-256 at ~70 instructions a byte; now ~46 (blocks hashed in place, rounds unrolled, rotates nested). RSA is 0.14 s a check |
| Verified images remembered | 1075 | 729 | 346 | A launch by path does not hash a file again that nothing has written since it was verified (`cpu/vcache.h`); at most ~11 s was repeat launches |
| X register allocation | 1034 | 698 | 336 | Linear scan over rbx and r12 to r15 (`language/CX_X_CODEGEN.md` §3.2): homes over the tree 158516 to 68015, weighted slot loads to three eighths. Every operation still goes through rax and rcx, and loops wanting more than five registers still spill |
| Division by a constant | 1035 | 700 | 335 | A literal divisor is a multiply and a shift (`language/CX_X_CODEGEN.md` §3.3), the blend's `/ 255` among them. Invisible here by construction: `-icount` charges every instruction the same, so a `div` (tens of cycles on the FX-8350) costs one tick and its three to six replacements cost more. Guest time cannot show a latency win; only the rig can |
| X propagation and dead code | 903 | 591 | 312 | An IR pass (`language/CX_X_CODEGEN.md` §3.4): values forwarded through slots whose address never escapes, so a parameter never assigned is its register and a local divisor reaches the divide as a literal; constants folded, dead code removed. Weighted over the tree: slot loads 288466 to 181806, spills 1332381 to 1014327 |
| Copies, narrow operations, flags | 839 | 540 | 299 | Emitter only (`language/CX_X_CODEGEN.md` §3.5-3.7): a copy or clear of up to 64 bytes as movs rather than `rep movsb`, 32-bit forms for narrow values, and a compare read only by its block's branch left in the flags rather than set into a 0/1 and tested. Weighted home stores and reloads down 7% and 6% |
| Caller-saved registers | 818 | 523 | 295 | rsi, rdi, r8 to r11 after the five callee-saved, each value given one only where nothing from its first use to its last clobbers it (`language/CX_X_CODEGEN.md` §4.2). Weighted spills 947474 to 220657, reloads 1106632 to 305444; small in guest time because `-icount` charges a register move and a memory move alike |
| Disk by DMA | 798 | 511 | 287 | ATA bus-master DMA (`drivers/storage/hardware/ata.c`, Haiku's `ata_adapter.cpp`) where the firmware selected a DMA mode, PIO the fallback; 362 self-tests. Each transfer is still waited on by polling and read a 4 KB block a call |
| Reads by extent | 794 | 508 | 286 | `cxfs_read_file` and `cxfs_read_at` read a file's contiguous whole blocks in one request (`drivers/storage/filesys/cxfs.c`), served by the disk layer 64 KB a DMA transfer, rather than one 4 KB block a call; only a partial last block is staged. The DMA wait is still polled: an interrupt wait needs a storage lock that sleeps (below) |
| Disk waits by interrupt | 782 | 508 | 274 | The storage lock a recursive lock held by a thread that sleeps (`sync/rmutex.h`); the ATA driver blocks for its channel's IRQ 14 or 15 under it rather than polling the bus-master status. The kernel tests' 12 s are the poll's instructions, which `-icount` charged; 363 self-tests |
| Faces checked once | 774 | 500 | 274 | `of_load` seals a face's memory object against writes before checking it, and a client's `of_map` believes the seal, reading only the header again (`system/CX_FONTS.md`, Aurora 2026-12-09); every client had walked both UI faces' glyphs again. A block cache was measured before this and not built (below) |
| Blend without divisions | 757 | 483 | 274 | `ds_over` and `ds_fade` scale the four channels in one u64 multiply, a lane divided by 255 as (t + (t >> 8)) >> 8; the layers test 11.9 s to 1.0 s, each gallery test ~10 s less. The total carries the blend test's new 7.5 s sweep against the division |
| Results passed on in rax | | 552 + 520 | | The x run in two parts since limits3a, each its own guest clock: 1149 + 985 s before (forwarding off, same tree). A result read once by the next instruction stays in rax, and `+ - * & | ^`, compares, loads and stores take a pool register or an immediate where it is (`language/CX_X_CODEGEN.md` §3.9); the memcpy loop ~45 instructions a word to 16. Settings' tests 2 to 5 times faster (apps' keys 235 s to 51 s, Appearance 314 s to 180 s) |

The X tests are two thirds of the boot (`language/CX_X_CODEGEN.md` for what
the X compiler does and does not do yet).

The disk's wait by interrupt (IRQ 14 and 15, 2.8a′4b) was not a driver change
alone: the storage lock spun with interrupts off from its first take, so a
thread inside `disk_read` could not block. It is now a recursive lock held
by a thread that sleeps (`sync/rmutex.h`); the ATA driver blocks for its
channel's interrupt under it and polls only where no block can switch away
(before the scheduler, the crash path). Under `-icount` the gain is the
instructions the poll spent; on the rig it is the CPU, free for other
threads during a transfer.

The target rig (FX-8350) has not yet run an -O2 kernel.

## 3. What comes next

In order (roadmap 2.8a′4b, then a′4c):

1. **A verified image remembered per file.** A signed program is checked
   once until the file changes, as XNU keeps a code signature with the vnode
   (`load_code_signature`).
2. **The disk read by DMA or interrupt, by extent.** Done. The block cache
   (Haiku's `block_cache.cpp`) was measured first and not built: at
   `c24367c` the self-tests read 4058 CXFS blocks, 1904 of them distinct,
   in 4.3 s guest, 2.5 s of it re-reads, so a cache could save at most
   ~0.3% (Aurora, 2026-12-09). The bitmap and the manifest are already
   held in RAM. On the rig, where a disk seeks, it may be worth it.
3. **Font faces checked once** and **the blend without divisions** (done).
4. **The deadlines brought back down** (done): the x-test runner 1500 s
   to 1000 s guest (its tests take 483 s), the gallery 450 s to 300 s (it
   takes 116 s); a full boot takes about two minutes of host time, so
   `verify-boot -t 600` is ample where `-t 1800` was needed.
5. **The X compiler's code** (a′4c): a register report with a committed
   baseline first, then linear-scan allocation and the simple optimisations
   (`language/CX_X_CODEGEN.md`).

## 4. Rules

- **Measure in guest time.** A host-time number goes in no table here.
- **Record the boot before and after** each change, with the commit, in
  the roadmap step; this table keeps the milestones.
- **A speed-up that changes what a test checks is not a speed-up.** Raise or
  lower a deadline in its own commit, with the reason.
