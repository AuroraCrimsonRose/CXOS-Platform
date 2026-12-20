# X: the code generator

**Status: the register report (§3.1) and linear-scan allocation over the callee-saved registers (§3.2), division by a constant (§3.3), propagation with dead code (§3.4), small fixed copies (§3.5), narrow operations (§3.6), conditions from flags (§3.7), caller-saved registers (§4.2) and results passed on in rax (§3.9) done.** Roadmap step 2.8a′4c (Aurora, 2026-11-26).
This document is the design that step implements; decisions marked
**Open** wait for Aurora.

Why it matters: the X tests are two thirds of a test boot (764 s of 1122 s
guest, `kernel/CX_PERFORMANCE.md`), and X programs (`displayd`, the toolkit,
the font rasteriser, the drivers) are the system's userland. Today the X
compiler does no optimisation at all.

## 1. Today

Two compilers, held to each other: the C# one (`devkit/CXEX.Lang`, the
reference) and the X one (`os/xc`, a port). Both lower the checked tree to
the typed IR (`IrLowering.cs`, `os/xc/ir.xfxn`; the form is
`devkit/CXEX.Lang/IR/IR.md`), and both emit x86-64 from it
(`X64Emitter.cs`, `os/xc/x64.xfxn`). The Differential tests require their
IR and assembly to match character for character, and the X compiler
compiles itself to a fixed point.

The IR and the emitter make code that is right and slow:

- **Every local and scalar parameter lives in a stack slot** (`slot $n`),
  read by `load` and written by `store`.
- **Every virtual register (`%n`) is defined once**, by an instruction that
  dominates every use, and **has a frame home**. An instruction loads its
  operands from homes into scratch registers (rax, rcx, rdx, rsi, rdi,
  r8 to r11), works, and stores its result.
- **No callee-saved register is used,** so prologues save nothing.

So `a = a + 1` on a local is four memory operations: load the slot into a
home, load the home and add, store to a new home, then load that home and
store it to the slot.

## 2. The rules this work keeps

1. **Both compilers change together, in the same commit.** Every pass is
   written in C# and ported to X, and the Differential tests and the fixed
   point hold them identical. A pass that is hard to port is a pass not to
   write: prefer the simple algorithm.
2. **Deterministic to the byte.** No decision may depend on hash order,
   addresses or timing. Ties break by block order, then register number.
3. **Measured first.** The register report and its committed baseline land
   before any optimisation, taken on today's back end, so each pass's gain
   is a diff of the baseline.
4. **Each pass can be switched off** (a `cxk` option), so a wrong result
   can be bisected to a pass, and a Differential test can compare with and
   without.
5. **Correctness is checked as before:** the IR verifier runs after every
   pass, and every pass gets sabotages that make its tests red.

## 3. Order of work

As the roadmap lists them:

1. **The register report.** A `cxk` command printing, per function: virtual
   registers, physical registers used, spills, reloads, and stack loads and
   stores, each weighted by loop depth. Its baseline is committed under
   `tests/perf/`. A test reds when a count rises; a Differential test holds
   `os/xc`'s report to `cxk`'s. Guest-time X benchmarks run beside it
   (glyphs, blend, layout).
   **Done:** `cxk asm --regs` (and `asmdump --regs`) prints, per function,
   `fn NAME vregs V regs P spills S reloads R loads L stores T depth D`:
   V registers with a frame home, P callee-saved registers used (0 today),
   S and R stores to and loads from homes, L and T IR loads and stores
   whose address is a frame slot (what §4.1 (b) can allocate), D the
   deepest loop. S, R, L and T are weighted by 8 to the block's loop depth
   (at most 8^7), the depth found as §4.3 says, back edges grouped by
   header so a `continue` is not a second loop. Each back end counts what
   it emits (`X64Emitter.Regs`). The baseline, `tests/perf/regs.baseline`,
   keys a function by name and the FNV-1a hash of its IR text: an edited
   source makes a new key, not a failure. `RegReportTests` holds every
   unchanged function to it exactly (a rise in a cost reds; so does an
   unrecorded fall, so a later rise back cannot pass) and reds when under
   half of it is still in the tree; regenerate with
   `REGS_BASELINE=update`. The benchmarks are not yet written.
2. **Linear-scan register allocation**, with stack homes as the fallback
   (§4).
   **Done** for the callee-saved registers (rbx, r12 to r15), as §4.2's
   first allocator: `X64Emitter.AllocateRegs`, `x6_alloc_regs`, on by
   default, off with `--no-regalloc` (`cxk asm`, `cxk compile`, `asmdump`,
   `xc`). Candidates are virtual registers up to 64 bits and slots whose
   address never escapes (§4.1 (b)); a load from an allocated slot is
   widened as one from memory is. Intervals run first to last mention in
   block order, stretched over each loop they reach into from outside (a
   slot's over any loop it touches); the least-weighted of the live ones
   and the new one is spilled whole. Each register used is saved in the
   prologue and restored before every return. Over the tree, weighted:
   homes 158516 to 68015, home stores 1700530 to 1332381, reloads 1730155
   to 1359977, slot loads 769388 to 288466, slot stores 265490 to 127785.
   Held by `X64RunTests` (`devkit/tests/x64/run/regalloc.xfxn`), two
   `X64BackEndTests` facts, a Differential fact with allocation off, and
   the fixed point. The rest of the spills are values in loops that need
   more than five registers: caller-saved registers came next (§4.2), the
   report having shown that pressure.
3. **Division by a constant as a multiply.**
   **Done** in the emitter, no IR change: `X64Emitter.DivByConst`,
   `x6_div_const`. A literal divisor of a udiv, sdiv, urem or srem is a
   shift (a power of two; signed, a negative dividend biased by |d| - 1
   first), else a multiply by m = ceil(2^E / d) and a shift: the dividend
   widened to 64 bits by its sign, E the smallest that keeps the excess
   m·d - 2^E within 2^(E-N) (N - 1 signed), so floor(m·x / 2^E) is the
   quotient for every N-bit x. Unsigned 32 bits is one `mulq` by
   ceil(2^64 / d); unsigned 64 bits may need 65 bits of m, taken as
   (m - 2^64) and the add form q = (t + (x - t) / 2) >> (p - 1); a d
   above 2^63 is a compare. Signed, the quotient is that floor plus one
   for a negative x, and a 64-bit m of 2^63 or more is multiplied as
   m - 2^64 with x added back. A remainder is x - q·d. A divisor of 0
   keeps its fault and a signed -1 its trap.
   Held by `X64RunTests` (`devkit/tests/x64/run/divconst.xfxn`: every
   width, the divisors that need each form, each against the divide over
   the ends of the type, the multiples beside them and 3000 pseudo-random
   dividends), an `X64BackEndTests` fact (no divide left; two magic
   numbers pinned) and the Differential facts. A divisor held in a local
   (`let k = 7; x / k`) is still a divide until propagation (4).
4. **Constant and copy propagation, and dead-code removal.**
   **Done** as an IR pass between the lowering and the back end (Aurora,
   2026-12-07): `IrPropagate.cs`, `os/xc/irprop.xfxn`; on in `cxk asm`,
   `cxk compile`, `asmdump` and `xc`, off with `--no-propagate`. `cxk ir`
   and `irdump` still print the lowering's IR, so the goldens and the IR
   facts keep guarding the front ends; `--propagate` prints the pass's.
   In rounds until one changes nothing: a slot whose address is only ever
   loaded or stored at is private, and a load from it is the value last
   stored or loaded in the block; one stored exactly once, in an entry
   block nothing jumps back to, is that value everywhere (so a parameter
   never assigned is its register, and `let k = 7; x / k` reaches the
   divide as a literal). Operations on constants of up to 64 bits fold (a
   divide by 0, or a signed one by -1, is left to trap or wrap at run
   time); a `brif` or `switch` on a constant is a `br`, and the blocks no
   longer reached go. Dead: a result unused whose instruction has no
   effect (a load only from a slot, never through a pointer: it may be a
   device), a store overwritten in its block before a read, and every
   store to a private slot nothing loads. The IR verifier runs on its
   result. Weighted over the tree: homes 68015 to 43839, spills 1332381
   to 1014327, reloads 1359977 to 1173662, slot loads 288466 to 181806,
   slot stores 127785 to 111456; 1059 functions cost less and 110 more,
   values kept live longer within a block crowding the five registers
   (`bd_pairs` worst: weighted 6828 to 8044). Held by `IrPropagateTests`
   (the run programs interpreted after the pass, every program's IR
   verified after it, and what must and must not go pinned),
   `devkit/tests/ir/run/propagate.xfxn` (each fold against the operation
   at run time), two Differential facts (`irdump --propagate`, and the
   back ends with it off) and the fixed point. Not done: algebra on
   non-constants, joining a block to its only successor, dropping the
   slots left unused. The boot 1035 s to 903 s guest, x tests 700 s to
   591 s.
5. **Small fixed copies without `rep movsb`.**
6. **Narrow operations,** working at the value's width where today it
   widens.
7. **Conditions from flags,** branching on the compare instead of storing a
   0/1 and testing it.

   **5 to 7 done** together in the emitter, no IR change
   (`X64Emitter.Peephole`, `e.peep` in `x64.xfxn`; on by default, off
   with `--no-peephole` on `cxk asm`, `cxk compile`, `asmdump` and `xc`):
   - a `copy` or `zero` of up to 64 bytes, and the copies of aggregate
     arguments and results, are movs through rax, 8 bytes at a time then
     4, 2 and 1 (`CopyBytes`, `x6_copy_bytes`); longer ones keep
     `rep movsb` / `rep stosb`. A copy onto itself is still exact; IR.md
     leaves other overlaps unspecified;
   - `+ - * & | ^`, `neg` and `not` on a value of 32 bits or fewer work at
     32 bits (`addl`, `imull`, ...): the low 32 bits are those of the
     64-bit form and the bits above a narrow value were already
     unspecified (§1). `imul r32` is the faster form on the FX-8350, and
     each loses its REX prefix. Divide, shift and compare already worked
     at the value's width;
   - a compare that is its block's last instruction, whose result nothing
     reads but that block's `brif` (`FindFused`, `x6_find_fused`: one
     use in the function), leaves its flags: the branch is a `jcc` on its
     condition, and the result gets no home and no register (it is not an
     allocation candidate). An i128 compare fuses too, on the flags of its
     `cmp`/`sbb` or `xor`/`or`. Any `brif` whose then-block comes next
     jumps to its else-block on the opposite condition instead of jumping
     over a `jmp`.
   Weighted over the tree (the baseline regenerated): home stores 1014327
   to 947474, reloads 1173662 to 1106632; 769 functions cost less, 4 more
   (fewer candidates move the allocator's victims: `ps_postfix`, three
   `tk_inspect`s). Held by `X64RunTests` (`devkit/tests/x64/run/peephole.xfxn`:
   copies of 1 to 65 bytes between guard bytes, unaligned; clears of 60 and
   80; aggregates by value in registers, on the stack and through the
   result pointer; each narrow operation wrapping and then widened; every
   condition at every width over five ascending values, branched on, and a
   compare read twice or not last), an `X64BackEndTests` fact (each form
   pinned, on and off), a Differential fact with it off, and the fixed
   point.
8. **CPU features beyond the FX-8350 baseline:** last, if at all.
9. **Results passed on in rax, operands where they are** (roadmap limits3b,
   2026-12-20; came after 8, from measuring a Settings start: CPU-bound
   everywhere, ~45 instructions an 8-byte copy). Off with `--no-forward`
   (`X64Emitter.Forward`, `x64e.forward`):
   - a result of up to 64 bits, not a fused compare's, read once in the
     function and by the very next instruction (the terminator after a
     block's last), in an operand that instruction fetches before it writes
     rax (`FindForward` / `Takes`, `x6_find_forward` / `x6_takes`), stays
     in rax: no put, no home, no register, not an allocation candidate.
     The second operand of `-`, a divide, a shift or a compare that is so
     is fetched into rcx before the first overwrites rax; for `+ * & | ^`
     it stays and the first is taken as the second would be;
   - a value put from rax and read next from rax, with nothing emitted in
     between, is not reloaded (`_putId`/`_putAt`, `put_id`/`put_at`);
   - `+ - * & | ^`, `cmp`, `addq` of a pointer add and a store take their
     source where it is: a pool register, or a constant as an immediate
     (a 64-bit one only if it sign-extends from 32; `imul $k, r, r`). A
     load or a store addresses through the pool register a pointer lives
     in, or through rax when it is passed on.
   The memcpy loop went from about 45 instructions an 8-byte word to 16.
   `xtest` from 405,912 instructions to 282,363 (−30%). Over the 1,399
   functions the register baseline still shared with the tree (its last
   regeneration was 2.8a′4c), weighted home stores 41266 to 23370 and
   reloads 103350 to 82687; 261 cost less, none more. In guest time the
   x run (two parts) went from 1149 + 985 s to 552 + 520 s
   (`kernel/CX_PERFORMANCE.md`). Held by
   `X64RunTests` (`devkit/tests/x64/run/forward.xfxn`: each operation with
   the passed-on value first and second, the imm32 edges, every store
   width with an immediate, loads and stores through computed and pool
   addresses, widen, compares, a switch, struct copies, a call's argument
   and result, a pointer add's offset, atomics), an `X64BackEndTests` fact
   (each form pinned, on and off, and fewer homes, spills and reloads in
   the frame-only back end), a Differential fact with it off, and the
   fixed point.

## 4. Register allocation

**Linear scan** (Poletto and Sarkar, 1999, "Linear Scan Register
Allocation", cited from memory). Number the instructions in block order,
give each allocatable value a live interval, walk the intervals by start,
and assign a free register or spill the interval that ends last. It is one
pass and one sort, easy to port to X, and its result depends only on the
order of the input. Graph colouring allocates better and is much harder to
port and keep identical; it is not planned.

### 4.1 What gets a register

Virtual registers alone would only help temporaries, because the locals
are in slots. Two ways to give them registers:

- **(a) Promote slots first (mem2reg).** Turn each slot whose address never
  escapes into virtual registers, which needs SSA with phi nodes or block
  parameters at joins. That is a new IR form, and both printers, verifiers
  and Differential dumps would change with it.
- **(b) Allocate the slots directly.** A slot whose address is never taken
  (used only as the address of `load` and `store` of one width) becomes an
  allocation candidate like a virtual register, with several definitions.
  Linear scan does not need SSA: an interval runs from the first definition
  to the last use in the numbered order, and is extended over any loop it
  is live across.

**Decided: (b)** (Aurora, 2026-12-06). It keeps the IR and its dumps as
they are, so the allocator sits entirely in the back end: the C# oracle
and `os/xc` need no new IR form in step, and the existing Differential
facts keep guarding the front end and lowering while the allocator is new.
It is also the smaller port. (a) also enables better constant propagation
later, so it stays open as a later step; the allocator sees only intervals
and should not care which produced them.

The risk is the "address never taken" test: letting an escaping slot
through is a miscompile, not a slowdown. That check gets its own sabotage
(pass one escaping slot, require a test to go red).

### 4.2 Registers

- **Allocatable:** rbx, r12 to r15 (callee-saved: no save around calls),
  and the caller-saved ones not used as scratch.
- **Scratch:** the emitter keeps rax, rcx and rdx for instructions that
  require them (divide, shift count, results), plus one more for addresses.
  The exact split is fixed by the report: the first allocator took only the
  callee-saved set, which is simple and right, and caller-saved registers
  came in a second step when the report showed the pressure.
  **Done** (2026-12-08): rsi, rdi and r8 to r11 are allocatable after the
  callee-saved five (`X64Emitter.Pool`, `x6_c8`); rax, rcx and rdx stay
  scratch. Each instruction and terminator has a clobber set
  (`Clobbers`/`TermClobbers`, `x6_clobbers`/`x6_term_clobbers`): every one
  for a call or syscall and for anything touching an i128 (two halves, the
  divide helpers), rsi for a divide or remainder (`DivByConst` keeps the
  dividend there), rsi and rdi for a copy, rdi for a clear, rsi and rdi for
  an aggregate return; the prologue's position, every one. An interval may
  take a caller-saved register only if no position from its start to its
  end, both included, clobbers it (prefix counts per register), so an
  operand never shares a register with the instruction's own scratch. An
  interval takes the lowest such free one first, else the lowest free
  callee-saved one; a spill evicts only an interval whose register the new
  one may take. The C# emitter checks the sets as it emits: every
  caller-saved register an instruction's text names (and every one for a
  `call` or `syscall`, rsi and rdi for `rep movs`, rdi for `rep stos`),
  other than where its own values live, must be in its set, or the compile
  stops (`CheckClobbers`). Over the tree, weighted: home stores 947474 to
  220657, reloads 1106632 to 305444, slot loads 181721 to 166147, slot
  stores 111526 to 99661; one function costs more (`dsv_init`, 46 to 54: a
  lightly used parameter keeps a callee-saved register the short values
  across its calls once evicted it from). Held by `X64RunTests`
  (`devkit/tests/x64/run/callersaved.xfxn`: values live across a copy, a
  clear, a divide by a constant, i128 work, direct and indirect calls, a
  switch, and narrow locals read back at their width), two `X64BackEndTests`
  facts, the Differential facts and the fixed point.
- **Frame pointer:** rbp stays the frame pointer (the kernel's panic walk
  and any debugger rely on the chain).
- An interval live across a call takes a callee-saved register or spills.
  A function saves the callee-saved registers it uses in its prologue.

### 4.3 Loops and weights

Loop depth weights both the report and the spill choice (spill the interval
with the lowest weighted use count, ties by order).

**Decided: the back end computes depth from back edges** (Aurora,
2026-12-06), rather than the IR recording it. Under §4.1 (b) the back end
must find back edges anyway, to extend an interval over a loop it is live
across; a block's depth is then the number of back-edge ranges containing
it. The IR and both printers stay as they are, and a depth computed from
the blocks being allocated cannot go stale when a later pass splits,
merges or reorders them. This is exact because X has no `goto`: control
flow is structured (loops, `break`, `continue`), so every back edge closes
a natural loop. If X ever gains unstructured jumps, revisit this.

## 5. The other passes

- **Division by a constant:** multiply by a magic number and shift
  (Granlund and Montgomery, 1994; *Hacker's Delight* ch. 10; cited from
  memory). Signed and unsigned, 32 and 64 bits; a divisor of zero keeps
  today's fault. The font rasteriser and the blend divide by constants in
  their inner loops.
- **Constant and copy propagation, dead code:** within a block first, over
  the whole function once (a) or an equivalent exists.
- **Small fixed copies:** an aggregate copy of up to 64 bytes as `mov`s.
- **Narrow operations** and **conditions from flags** are emitter changes
  with no IR change.

## 6. Testing

- Every pass: a Differential test that `os/xc` matches `cxk` with the pass
  on, the fixed point, and the full boot.
- The register report's baseline: a rise is a failure; a fall updates the
  baseline in the same commit as the change that earned it.
- Sabotages for each pass: an allocator that hands two live values one
  register, a callee-saved register not restored, a wrong magic number,
  a propagated constant across a store. Each must red a test that already
  exists or one added with the pass.
- Guest time before and after, recorded in `kernel/CX_PERFORMANCE.md`.
