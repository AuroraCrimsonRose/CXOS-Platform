# CXK: how the kernel is compiled

The rules the kernel's code is compiled under, why each one is there, and
what a contributor must do to stay inside them. The flags themselves are
`KCFLAGS` in `tools/cmake/CMakeLists.txt`; this document is their reason.
Measurements of what the build buys are in
[`CX_PERFORMANCE.md`](CX_PERFORMANCE.md).

## 1. The flags

| Flag | Why |
|---|---|
| `--target=x86_64-elf -ffreestanding -fno-pic` | No host libc, no hosted assumptions, one fixed kernel address range |
| `-mcmodel=kernel` | The kernel lives in the top 2 GB; addresses fit a sign-extended 32-bit immediate |
| `-mno-red-zone` | An interrupt pushes its frame below RSP in ring 0; a red zone there would be overwritten |
| `-mno-sse -mno-sse2 -mno-mmx -mno-implicit-float` | **Never dropped.** The kernel saves no SIMD state on a switch; clang otherwise uses XMM registers for plain integer copies (it did on x86-32, in `pmm_init`) |
| `-fno-stack-protector` | No canary runtime in the kernel |
| `-fno-omit-frame-pointer` | A panic names its callers by walking the frame chain (`panic_stack_walk`, `arch/x86_64/idt.c`) |
| `-O2` | Since 2.8a′4b (2026-11-26). Before it, no `-O` at all: clang's -O0, which nothing chose |
| `-fno-strict-aliasing` | The kernel reads structs through byte pointers and back |
| `-fwrapv` | Signed overflow wraps, as -O0 happened to give |
| `-fno-delete-null-pointer-checks` | A null check after a load stays a check |
| `-Wall -Wextra -Werror -Wshorten-64-to-32` | A pointer, `paddr_t` or `size_t` squeezed through `uint32_t` is an error, not a silent truncation |

x87 stays enabled (no `-mno-80387`) so that `lib/math/kmath.c` and
`arch/x86/fpu.c` can be wired in by a source-list change once FPU state is
saved on a switch; neither is in the build today.

The last three `-f` flags are the three Linux builds with. The kernel was
written under -O0 and these keep the rules it was written to; dropping one
is a code audit, not a flag change.

**The executive** (`os/executive/executive.c`, ring 3) has its own command
with the same optimisation and warning flags (since 2.8a′4b; before, no `-O`
and no warnings). Its syscall wrapper is an inline `call` into the system
page, so its clobber list (`rcx`, `r11`, `"memory"`) is what keeps the
compiler from holding a value across it. The `exec-*` sabotages in
`tests/sabotage/2.8ap4b.sab` check it through the full boot
(`expect = full`), since no self-test covers the executive.

**Not built at -O2:** X programs, compiled by the X compiler, which has no
optimiser yet (`language/CX_X_CODEGEN.md`).

## 2. The build checks itself

The self-test **"kernel built at -O2, signed wrap, no strict aliasing"**
(`test_kernel_build`, `kernel/ktest.c`) asks the generated code, not the
flag list:

- `__OPTIMIZE__` is defined (at -O0 the other probes cannot tell);
- `x + 1 > x` on `INT_MAX` is false, so overflow wrapped (`-fwrapv`);
- a store through a `short *` into an `int` is seen by the next `int` load
  (`-fno-strict-aliasing`).

The probes are `noinline` and take their arguments through volatiles, so
nothing folds at the call. `-fno-delete-null-pointer-checks` has no probe:
one would have to load through null.

## 3. Ordering against hardware and other CPUs

At -O0 every access went to memory in program order, and code that relied on
that was right by accident. At -O2 the compiler keeps values in registers,
merges and reorders loads and stores, and hoists loads out of loops. The
rules:

1. **Device registers only through `drivers/iowin.c`** (`iowin_read*`,
   `iowin_write*`). Its accesses are volatile and have a compiler barrier
   (`__atomic_signal_fence`) on each side, so descriptors and buffers written
   for a DMA engine are in memory before the write that tells the device to
   look, and nothing is read from them before the read that says they are
   ready. x86's own ordering (stores in order, uncached MMIO) needs nothing
   more; a weaker architecture's `iowin.c` adds fences.
2. **Port I/O** (`arch/x86/pio.h`) has a `"memory"` clobber on each
   instruction, so it is a compiler barrier too. Only `iowin.c` includes it.
3. **A spin-wait** calls `arch_cpu_relax()` (`pause` with a `"memory"`
   clobber), which makes the compiler read the polled value again each time.
4. **Memory another CPU writes** is read with `__atomic_load_n` and written
   with `__atomic_store_n` (or under a lock, whose operations are barriers).
   A plain load of a flag in a loop may be read once and never again.

A wait that relies on another thread running on the same CPU without
yielding holds that CPU at -O2. 1.6c3's two pipe-kill sabotages became
`expect = hang` for that reason: the broken loop no longer yields by
accident.

## 4. Test builds

`CXK_TEST_HOOKS=1` (`tools/cmake/cxk_flags.cmake`, today every build; the
default in `config.h`) adds the failure and race hooks (`diag/testhook.h`),
the lock-order checker (`CX_LOCK_ORDER.md`), and free-page poison
(`CX_PHYS_MEMORY.md` §3). Unarmed, a hook costs a load and a branch; 0
compiles them out, and the self-tests that need them fail rather than skip. The poison covers pages free from
boot too: at -O2 a zeroing check passed on a page nobody had touched since
boot, so 1.9c's `stack-not-zeroed` stayed green until they were poisoned.

## 5. Writing sabotages against an optimised kernel

- **A sabotage that leaves a function unused does not build** (`-Werror`).
  Keep it referenced (`(void)fn;`) rather than deleting the warning.
- **Dead code is gone.** A sabotage on a branch the compiler can prove is
  never taken changes nothing; check that the edit reaches the generated
  code before reading green as a gap.
- **A broken loop may now spin.** Use `expect = hang` and say why.
- **Rerun every sabotage when the flags change.** 2.8a′4b's rerun
  (`CX_ROADMAP.md`, 2.8a′4b) found one real gap among 466.
