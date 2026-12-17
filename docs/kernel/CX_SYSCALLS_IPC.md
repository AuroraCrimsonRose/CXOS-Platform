# Syscalls, the ABI and IPC
### CX Design Spec: Aurora Tejeda / CATX Systems

> **Status: DESIGN, for x86-64.** The interface between programs and the
> kernel, and between programs. The ABI as built is `abi/cxk_abi.h` until this
> lands. The kernel side of IPC (queued calls, reply tokens, badges) is
> `kernel/CX_KERNEL_PLAN.md` §6; this document is the interface.

---

## 1. Where it stands

| Area | Today | Problem |
|---|---|---|
| Entry | `int 0x80`, a number and two arguments (`syscall_dispatch(num, a1, a2)`) | Slow on x86-64; two arguments force a structure for almost everything |
| Shape | 62 numbers, one operation each: step 6a2c split every multiplexer, `SYS_FILE_OP` last (§9.5) | Solved: a number hid up to 18 operations, so tracing, recording and filtering saw "a file call" and nothing more, and each multiplexer re-implemented dispatch |
| Structures | Raw pointers and `int` inside shared structures | Layout changes with pointer size; every structure changes on x86-64 |
| Widths | `ticks` in 32-bit milliseconds; timestamps 32-bit. Sizes and offsets are `u64` since step 6a2d (§9.5) | Ticks wrap after 49 days; dates stop in 2106. Solved for sizes: files stopped at 2 GB |
| Authority | `GRANT_*` bits on the process; handles are small `int`s with no rights | A handle carries no rights of its own; a stale handle number can name a new object |
| Devices | Drawing (`SYS_FB_DRAW_TEXT`), keyboard and mouse are syscalls; input needs no capability | The kernel draws pixels; any process can read another's keys |
| Arguments | A fixed page at `USER_ARGS_BASE` | An x86-32 address in the ABI |
| Errors | 15 codes | No timeout, peer-closed, wrong-type or rights-denied distinction |
| IPC | Calls queue with reply tokens and badges, up to 64 KiB and 16 handles each way (ABI 21, §7); notifications with minted signallers (ABI 22); memory objects, mapped on first touch (ABI 23), sealed and travelling (ABI 24); priority passed through calls (ABI 25); the executive defines messages informally | No types |
| Definition | Since step 6a1, `abi/kernel.xfil`: `cxk_abi.h`, the X prelude's constants and structures, and its plain syscall wrappers are generated from it (§9.5). The prelude's helpers are by hand. Since 6a3a every image records the ABI hash and the loader compares it | The interface it describes is still this table's |

The good parts stay: user copies that validate and recover from faults
(`usermode.c`), capability attenuation at spawn, the broker model, and
`check-abi`.

## 2. How the others do it

- **Linux and Serenity:** one large flat table (Serenity has 158 entries in
  `Kernel/API/Syscall.h`), POSIX-shaped, file descriptors and signals.
- **NT:** about 400 `Nt*` calls in a generated service table
  (`KSERVICE_TABLE_DESCRIPTOR`, `ke.h`); handles with access masks; `NTSTATUS`
  codes; ALPC for messages.
- **Redox:** 36 syscalls (`syscall/src/number.rs`). Everything else is a
  "scheme" served by a user-space daemon, reached by opening a path; the
  operations become messages (`schemev2.rs`).
- **XNU:** Mach messages carrying port rights and out-of-line memory
  (`ipc_kmsg_copyin_*_descriptor`, `osfmk/ipc/ipc_kmsg.c`); MIG generates the
  stubs from `.defs` files (46 in `osfmk/mach`). BSD syscalls alongside.
- **Haiku:** `gensyscalls` generates the table from a header; services talk
  through ports and `BMessage`.
- **Serenity IPC:** `.ipc` files (`WindowServer/WindowClient.ipc`) compiled
  into C++ client and server classes.
- **Fuchsia** (public, not in the tree): about 170 syscalls, every one an
  operation on a handle with rights; all defined in one interface language;
  programs may only enter the kernel through the vDSO; every service is a typed
  FIDL protocol. The closest model for CXOS.

## 3. Principles

1. **Small, handle-shaped kernel interface.** Almost every syscall takes a
   handle first and is checked against that handle's rights. One number per
   operation: no multiplexers.
2. **Everything else is a typed service over IPC.** Display, input, audio,
   network configuration, settings, the Process Manager. The GUI and the CLI
   are both clients (roadmap: GUI first, never GUI only).
3. **One definition generates everything.** Syscalls and service interfaces
   are written once (§9) and generate the C header, the kernel dispatch table,
   the X bindings, the C# prelude, the trace decoder and the reference pages.
   Nothing is kept in step by hand.
4. **No ambient authority.** No syscall takes a pid, a global name or an
   absolute path as authority. Paths are always relative to a directory handle.
5. **Every blocking call takes a deadline**, absolute, on the monotonic clock.
6. **Fixed widths everywhere.** The ABI means the same thing to C, X and C#.

## 4. Calling convention (x86-64)

- **Entry:** the `syscall` instruction. Number in `rax`; arguments in `rdi`,
  `rsi`, `rdx`, `r10`, `r8`, `r9` (`rcx` and `r11` are taken by the
  instruction). Six register arguments, so most calls need no structure.
- **Return:** `rax` holds a signed 64-bit status: zero or a positive value on
  success, a negative error code on failure. Further results go through
  output pointers.
- **Only from the system page.** The kernel maps a read-only system page into
  every process (§8) holding the syscall stubs, and refuses a `syscall` whose
  return address lies outside it (Fuchsia's vDSO rule; OpenBSD pins syscalls
  to libc the same way). Injected code cannot call the kernel directly, and
  numbers can change freely because only the system page knows them.
- **Kernel side:** `swapgs`, a per-CPU kernel stack, SMAP's `stac`/`clac`
  around user copies where CPUID reports SMAP. Page-table isolation (KPTI)
  only on CPUs that need it; AMD CPUs, the rig's included, do not.
- **User memory** is always a pointer and a length, validated once at entry
  (the `*user` slice of `language/CX_X_PLAN.md` §3) and copied with the
  fault-recovering copy that exists today.
- **One recording point:** every call passes one function on entry and exit
  (`kernel/CX_KERNEL_PLAN.md` §2.1). Tracing, record and replay, and
  per-syscall statistics hang off it.

## 5. ABI rules

- Little-endian. Integers have explicit widths. Sizes, offsets and counts are
  `u64`. User addresses inside structures are `u64`, never pointer types.
- Structures have no implicit padding; padding is a named field that must be
  zero. The generator checks this.
- Booleans are `u8` (0 or 1; anything else is `E_INVALID_ARGS`). Enumerations
  are `u32`. Unknown flag bits are refused, never ignored, so a flag can be
  given a meaning later without old programs having passed garbage in it.
- Strings are a pointer and a length, UTF-8, not NUL-terminated.
- **Time** is `i64` nanoseconds: the monotonic clock since boot, and UTC since
  1970 as a separate clock. Neither wraps in practice.
- **Handles** are `u32`: an index into the process's table plus generation
  bits, so a closed handle's number does not silently name the next object put
  in that slot. 0 is never a valid handle.
- **The image records the ABI's hash.** The loader refuses a program built
  against a different ABI with a clear message, instead of letting it run
  against the wrong numbers.

## 6. Errors

One list, generated, shared by syscalls and services. Each syscall's
definition lists the errors it may return; debug kernels check the returned
error against that list.

| Code | Meaning |
|---|---|
| `E_OK` | |
| `E_INTERNAL` | a kernel bug; never expected |
| `E_NOT_SUPPORTED` | no such operation (an unknown syscall number included), or not for this object |
| `E_INVALID_ARGS` | malformed arguments, unknown flags, bad alignment |
| `E_BAD_ADDRESS` | user memory not mapped or not accessible |
| `E_BAD_HANDLE` | not a live handle in this process |
| `E_WRONG_TYPE` | the handle names the wrong kind of object |
| `E_ACCESS_DENIED` | the handle lacks a right, or policy forbids it |
| `E_NO_MEMORY` | commit refused (strict commit, `kernel/CX_KERNEL_PLAN.md` §9.4) |
| `E_NO_RESOURCES` | a table or budget is full |
| `E_OUT_OF_RANGE` | an offset or size beyond the object |
| `E_BUFFER_TOO_SMALL` | the output buffer is too small; the size needed is returned |
| `E_TIMED_OUT` | the deadline passed |
| `E_CANCELED` | the wait or call was canceled |
| `E_PEER_CLOSED` | the other end is gone |
| `E_SHOULD_WAIT` | nothing ready now; wait and retry |
| `E_BUSY` | in use; try later |
| `E_ALREADY_EXISTS`, `E_NOT_FOUND` | names |
| `E_NOT_DIR`, `E_IS_DIR`, `E_NO_SPACE`, `E_IO`, `E_CORRUPT` | storage |
| `E_DEADLOCK` | as today, for file locks |
| `E_PROTOCOL` | an IPC message did not match its interface |

There is no `EINTR`: with no signals, nothing interrupts a call.

**As built (roadmap step 6a2b, `CXK_ABI_VERSION` 4).** The values are negative,
`E_OK` 0 and the rest -1 to -25 in the table's order, in `abi/kernel.xfil`.
Each old code became the new one that names the same condition, chosen per
site where one old code covered several: `E_RANGE` is `E_BUFFER_TOO_SMALL` for
an output buffer (object info, the MAC, a receive, the cwd) and
`E_OUT_OF_RANGE` elsewhere; `E_NOMEM` is `E_NO_RESOURCES` for a full table
(handles, endpoints, open files, mapping slots, address space), `E_NO_SPACE`
for a full volume, and `E_NO_MEMORY` for frames, heap and the commit quota;
`E_AGAIN` is `E_BUSY` (a lock conflict, an endpoint with a call in flight);
an endpoint closed under a waiting call is `E_PEER_CLOSED`, under a waiting
receive `E_CANCELED`. No call returns the size needed with
`E_BUFFER_TOO_SMALL` yet, and nothing yet returns `E_WRONG_TYPE`,
`E_TIMED_OUT`, `E_SHOULD_WAIT`, `E_CORRUPT` or `E_PROTOCOL`.

## 7. The syscalls

About 60 operations, grouped by object. Names are `object_verb`.

**Handles and objects:**
`handle_close`, `handle_duplicate(h, rights)` (rights can only shrink),
`handle_replace(h, rights)`, `object_info(h, topic, buf)` (type, rights, kernel
id, name, grant chain, statistics), `object_set_name`.

**Waiting and time:**
`object_wait(h, signals, deadline)`, `queue_create`, `queue_register(q, h,
signals, key)`, `queue_wait(q, events, max, deadline)`, `queue_cancel`,
`event_create`, `object_signal(h, clear, set)` (events and user-defined
signals), `timer_create(clock, slack)`, `timer_set(t, deadline, period)`,
`timer_cancel`, `clock_read(clock)` (normally served from the system page
without entering the kernel).

*First form, ABI 13:* `SYS_OBJECT_WAIT` is `object_wait(h, signals,
timeout_ms, seen)`: a relative timeout in milliseconds (0 looks without
waiting, `WAIT_FOREVER` has no limit) until item 2's timers give deadlines.
It needs the generic `HRIGHT_WAIT`; a type with no signals refuses it
(`E_NOT_SUPPORTED`), and a signal the type does not define is
`E_INVALID_ARGS`. Signals are a word on every object (`kobj.signals`); the
queue will read the same word.

*Deadlines and timers, ABI 17 (Phase 1.2a):* `SYS_CLOCK_MONOTONIC(*u64)`
reads the monotonic clock, nanoseconds since boot. `object_wait`'s third
argument is now an absolute **deadline** on it: one already passed (0 among
them) only looks, and `DEADLINE_NEVER` (2^63-1, the top of the `i64` range
above, 292 years) or anything later has none. A deadline is any value, with no
`SLEEP_MAX_MS` cap: a far one costs nothing a wait with none does not. A
**timer** (`SYS_TIMER_CREATE`, a handle with `HRIGHT_WAIT`, `HRIGHT_ARM` and
`HRIGHT_DUPLICATE`, unprivileged) fires once at a deadline and sets
`SIGNAL_TIMER_FIRED`. `SYS_TIMER_SET(t, deadline)` (`HRIGHT_ARM`) clears the
signal and arms it in place of any deadline it had; a passed one fires at once,
and `DEADLINE_NEVER` is `E_INVALID_ARGS`. `SYS_TIMER_CANCEL(t)` disarms and
clears. It lasts while a handle or a wait on it does, so a thread still
waiting when another closes the last handle is still woken. The timer's signal is the first that
can be cleared. Not yet: a choice of clock (there is one) and a
period. A periodic waiter re-arms for the deadline it wants next, so drift
stays its own decision. `u64` constants are new in the `.xfil` for
`DEADLINE_NEVER`, held to 2^63-1.

*The wall clock, ABI 48 (2.8c5e1):* `clock_info` carries `wall_ns`,
nanoseconds since 1970 UTC (0 while the time is not known), where it came
from (`CLOCK_SRC_NONE`, `_RTC`, `_SET`), the slew not yet applied and the
hardware clock's offset; its `epoch` seconds are gone. The kernel reads the
hardware clock once at boot and keeps the wall clock on the monotonic one
(`lib/time/wall.c`, `drivers/char/wallclock.c`), so a read touches no port.
`SYS_CLOCK_SET(op, value)` is for platform-signed programs alone, as Haiku's
`_user_set_real_time_clock` is root's and Serenity's `sys$clock_settime` the
superuser's: a certificate's dates mean only what the clock says
(`system/CX_NETWORK.md` §4a item 7). `CLOCK_OP_SET` steps it (2000 to 2099,
what every PC's clock holds); `CLOCK_OP_SLEW` moves it by up to a second at
500 ppm, adjtime's rate, for the NTS client to come; `CLOCK_OP_RTC_OFFSET`
says the hardware clock keeps local time that far ahead of UTC (Haiku's
`_user_set_real_time_clock_is_gmt`, for a machine shared with Windows). The
first offset after boot rereads the boot's reading if nothing has set the
clock since; a later one only rewrites the hardware clock. Every op writes
the hardware clock, in whole seconds, with the time the clock is going to.

*Deadlines met at their time, ABI 19 (Phase 1.2c):* the clock is the TSC,
calibrated against the PIT at boot and scaled to nanoseconds by a multiply and
a shift (`lib/time/clockscale.h`), carried on from the tick count so it never
steps back; without a TSC it stays the 1 ms tick. The local APIC's timer, one
shot, is programmed for the earliest thing due: the running thread's slice,
the first sleeper, the first timer, a stopping process's grace. An idle CPU
drops its slice and so sleeps until something is due, up to a second at a
time, with the PIT masked. A deadline is met when it comes, not at the next
millisecond. Without a local APIC, or a TSC to calibrate its timer against,
the 1000 Hz PIT stays the source and deadlines go back to its ticks.
`SYS_TIMER_CREATE(slack)` takes the nanoseconds a timer may fire after its
deadline (Linux's hrtimer soft and hard expiry): the hardware is set for the
earliest latest time among the armed timers, and when it fires every timer
whose deadline has come fires with it, so timers near each other cost one
interrupt. Slack 0 is exact; a deadline plus slack past `DEADLINE_NEVER` is
held there.

*Queues, ABI 18 (Phase 1.2b):* the numbers 0x60-0x6F, unprivileged.
`SYS_QUEUE_CREATE` gives a handle with `HRIGHT_WAIT`, `HRIGHT_REGISTER` and
`HRIGHT_DUPLICATE`. `SYS_QUEUE_REGISTER(q, h, signals, key)` (`HRIGHT_REGISTER`
on the queue, `HRIGHT_WAIT` on `h`, signals checked as `object_wait` checks
them) adds a registration under a caller's `u64` key, armed. It is **one-shot**,
as XNU's `EV_DISPATCH` knotes are: when one of its signals is set it becomes
ready, once; `SYS_QUEUE_WAIT(q, *queue_event, count, deadline)` takes up to
`count` ready keys (at most `QUEUE_EVENTS_MAX`, 16; a larger count is the
array's size, not an error), oldest ready first, each with the object's signal
word at that moment, and leaves them idle; `SYS_QUEUE_ARM(q, key)` arms one
again. Arming and registering look at the signals as they are, so a signal set
while a key was idle is not missed, and a key goes to one waiter, never to every
thread waiting. `SYS_QUEUE_UNREGISTER(q, key)` removes one, ready or not. A
registration holds its object as a handle does, until it is unregistered or the
queue goes; the queue's `SIGNAL_QUEUE_READY` says a key is ready, so
`object_wait` on a queue looks without taking. Refused: a key in use
(`E_ALREADY_EXISTS`), an unknown key (`E_NOT_FOUND`), more than
`QUEUE_REGISTER_MAX` (64, `E_NO_RESOURCES`), and a queue on a queue
(`E_WRONG_TYPE`), which could hold itself. Each object keeps its registrations,
and setting a signal readies the armed ones under the wait lock, so the tick
(a timer firing) pays only for the registrations on that one object. Not yet:
`queue_cancel` as a wake for another thread, user packets, and an edge-triggered
form; none has a user.

**Processes, threads and jobs:**
`process_spawn(spec)` (§10), `process_exit(code)`, `process_stop(p, deadline)`,
`process_kill(p)`, `thread_create(p, entry, stack, arg)`, `thread_exit`,
`thread_set_priority`, `thread_yield`, `job_create(parent, limits)`,
`job_set_limits`. A thread waits on a process, thread or job handle to learn
how it ended (`kernel/CX_KERNEL_PLAN.md` §4).

*First form, ABI 13:* `SYS_SPAWN` and `SYS_EXEC_PATH` return a process handle
with `HRIGHT_WAIT`, `HRIGHT_INSPECT` and `HRIGHT_DUPLICATE`. It is signalled
`SIGNAL_PROCESS_ENDED` by its last thread on the way out, after its handles
close (not later by the reaper, which a lone waiter would wait for
forever); `object_info` with
`OBJINFO_PROCESS` (`HRIGHT_INSPECT`) gives the pid and how it ended
(`PROC_EXITED` and the code, `PROC_CRASHED` with the vector, the instruction
and a page fault's address, `PROC_NOT_STARTED`). The record, and its pid, go
when it has ended and its last handle is closed.

*Kill, ABI 14:* `SYS_PROCESS_KILL(h)` needs `HRIGHT_KILL` on the handle (spawn
gives it) and no grant. It notes `PROC_KILLED` with the caller's pid
(`process_info.killer`) at once, so a later way out does not replace it, and
returns before the process has gone; wait for `SIGNAL_PROCESS_ENDED`. Each
thread leaves at a safe point, never from the middle of a call: on the way
back to ring 3 from a syscall (the gate's last step) or from an interrupt
taken in ring 3, which reaches a thread spinning there. A thread that is
blocked is woken. The scheduler's waits do not block a thread whose process is
being killed, and each wait site undoes what it registered and returns
`E_CANCELED`: the IPC receiver slot, the keyboard waiter, the file-lock wait
list, the object's waiter list; a sleep just ends early. An IPC call killed
before the receiver took the request withdraws it. Killed after, the
transaction stays until the reply, which gets `E_PEER_CLOSED`, so no later
caller gets that reply instead of its own. Killing an ended process is 0 and
changes nothing.

*Stop, ABI 15:* a process names one of its receive endpoints with
`SYS_PROCESS_STOP_ENDPOINT(h)` (`HRIGHT_RECV`; 0 for none; it lasts until the
process ends). `SYS_PROCESS_STOP(h, deadline_ms)` needs `HRIGHT_STOP`, which
spawn gives and which is meant to be handed out freely. It leaves a
`stop_notice` (`NOTICE_STOP`, the stopper's pid, the deadline) on that
endpoint, and the next `ipc_recv` there returns it ahead of any staged call,
from sender `IPC_SENDER_KERNEL` (-1). A notice is not a call: nothing is taken,
and `ipc_reply` after it is `E_INVALID_ARGS`. A process that exits in answer
ends `PROC_EXITED` with its own code; one still running at the deadline is
ended the way a kill ends it, noted `PROC_STOPPED` with the stopper's pid.
With no endpoint registered, or one whose last handle has closed, nothing can
ask it, and it is ended at once. A second stop moves the deadline closer,
never later. Deadlines are checked on the tick, in milliseconds, until item 2's
timers. Found on the way: `ipc_reply` answered a staged call that had not been
received; it now needs one `ipc_recv` delivered and not yet answered.

*Jobs, ABI 16:* a job holds a group of processes under one memory and thread
budget (NT's job objects, nested as in Fuchsia). The kernel's job is the root;
every process is in exactly one, for life: the one `spawn_args.job` names
(`HRIGHT_ASSIGN`; 0 for the spawner's own). `SYS_JOB_CREATE(parent, limits)`
makes one below `parent` (`HRIGHT_ASSIGN`; 0 for the caller's job), at most
`JOB_DEPTH_MAX` (8) below the root, and needs no grant: a job can only narrow
what its parent already allows. `job_limits` gives bytes of committed memory
and a count of threads, 0 for no limit of its own. A charge is checked against
the job and every job above it and is taken from all of them or none:
`vm_map` and the kernel's own charges past a limit are `E_NO_MEMORY`, and a
thread past one makes spawn `E_NO_RESOURCES`. `SYS_JOB_SET_LIMITS`
(`HRIGHT_SET_LIMITS`) may set a limit below what is in use; nothing is taken
back, the next charge is refused. `SYS_OBJECT_INFO` with `OBJINFO_JOB`
(`HRIGHT_INSPECT`) gives the limits, the use, the peak memory, the processes
and whether it was killed. `SYS_JOB_KILL(h)` (`HRIGHT_KILL`) kills every
process in the job and in the jobs below it, each ending `PROC_KILLED` with
the killer's pid, and closes all of them: a job or a process made in one
afterwards is `E_CANCELED`. `SIGNAL_JOB_ENDED` is set once a killed job holds
no process. A job lives while a handle, a process or a job below it holds it.

**Memory:**
`mem_create(size, flags)`, `mem_read`, `mem_write`, `mem_set_size`,
`mem_seal(m, seals)`, `vm_map(m, offset, len, prot, flags)`,
`vm_unmap(addr, len)`, `vm_protect(addr, len, prot)`.

**Synchronisation:**
`futex_wait(addr, expected, owner, deadline)`, `futex_wake(addr, count)`,
`futex_requeue`.

**IPC** (§11):
`channel_create` (returns a receive handle and a send handle),
`channel_mint(send, badge)`, `ipc_call(send, msg, handles, reply, deadline)`,
`ipc_send(send, msg, handles)` (one way), `ipc_receive(recv, buf, handles,
deadline)` (returns a reply token and the badge), `ipc_reply(token, msg,
handles)`.

*Queued calls, ABI 20 (Phase 1.3a):* `SYS_EP_CREATE` gives the receive handle
(`HRIGHT_RECV`, `HRIGHT_WAIT`, `HRIGHT_DUPLICATE`). Callers hold **send
handles**, their own object (`OBJ_TYPE_SEND`), which keep the endpoint but no
handle on it: `SYS_EP_MINT(h, badge, rights)` (`HRIGHT_RECV`) makes one, with
rights from `HRIGHT_SEND | HRIGHT_DUPLICATE` only, and spawn gives the child
one with badge 0 for its broker. `SYS_IPC_CALL` (`HRIGHT_SEND`; anything else is
`E_BAD_HANDLE`) queues the call in order, up to `IPC_MSG_MAX` (64 KiB) each
way; its buffer, the larger of request and reply capacity, is charged to the
caller's job (`E_NO_MEMORY` past the limit). `SIGNAL_EP_READABLE` is set while
a call or a stop notice waits, and when the endpoint closes. `SYS_IPC_RECV`
fills an `ipc_msg_info` (badge, length, reply capacity, sender pid, reply
token) and gives the token, a handle with `HRIGHT_REPLY` (`OBJ_TYPE_REPLY`). A
call longer than the buffer is `E_BUFFER_TOO_SMALL` with the info filled and
no token; it stays first. `SYS_IPC_REPLY(token)` answers in any order and
closes the token; a reply past the capacity is `E_BUFFER_TOO_SMALL` and a bad
buffer `E_BAD_ADDRESS`, both keeping the token. Closing a token unanswered
fails its caller with `E_PEER_CLOSED`; closing the receive handle fails every
queued call and every later one the same way. A killed caller's queued call
leaves the queue; a taken one is answered into nothing (`E_PEER_CLOSED` to
the server). A stop notice comes first, as before, from `IPC_SENDER_KERNEL`
with no token.

*Handles in messages, ABI 21 (Phase 1.3b):* a request and a reply each carry
up to `IPC_HANDLES_MAX` (16) handles, named by an array of `ipc_handle`
(`handle`, `op`, `rights`, `reserved` 0). `IPC_HANDLE_MOVE` takes the handle
out of the sender's table with its grant; `IPC_HANDLE_COPY` needs
`HRIGHT_DUPLICATE` and makes a new grant whose parent is the source's.
`rights` is a subset of the handle's (`IPC_RIGHTS_SAME` keeps them); rights
only shrink. Every entry is checked before any is taken, and a refusal
leaves every handle where it was: a bad handle is `E_BAD_HANDLE`, a growing
right or a copy without duplicate `E_ACCESS_DENIED`, an op that is neither or
a handle named twice `E_INVALID_ARGS`, more than 16 `E_OUT_OF_RANGE`, a
nonzero `reserved` `E_INVALID_ARGS` (all before the endpoint or token is
looked up). The endpoint or token the message goes through cannot travel in
it: `E_NOT_SUPPORTED`. Every other type travels. An open file takes its
locks along, since they belong to the open file (as XNU's OFD locks and
Haiku's flock do), and whoever holds it can unlock them. Each lock remembers
the thread that took it only for the `E_DEADLOCK` check; once the file's
handle travels that is unknown and the check passes over the lock, so a
cycle through it hangs instead of being refused (XNU `kern_lockf.c`).
A handle in flight keeps its object's handle count, so
`last_handle` does not fire on the way. `ipc_call_args` names the request's
handles (`handles`, `handle_count`) and where the reply's land
(`reply_handles`, `reply_handle_cap`); `SYS_IPC_RECV` takes `handles` and
`handle_cap`, and `ipc_msg_info` tells both counts. More handles than
`handle_cap` is `E_BUFFER_TOO_SMALL`, like bytes, and the call stays first; a
reply with more than `reply_handle_cap` is `E_BUFFER_TOO_SMALL` and keeps the
token. The received handles and the token land together, or the call is
requeued (`E_NO_RESOURCES`). A call that fails after queuing (`E_PEER_CLOSED`,
a killed caller) closes the handles it carried.

*Notifications, ABI 22 (Phase 1.3c):* a notification is a 64-bit word
(`OBJ_TYPE_NOTIFY`, seL4's notification objects). `SYS_NOTIFY_SIGNAL(h, bits)`
ORs bits into it, so signals before a take combine and a signaller never
blocks or fills anything up; `SIGNAL_NOTIFY_PENDING` is set while any bit is,
and a thread waits for it as for any signal, with `object_wait` or a queue.
`SYS_NOTIFY_TAKE(h, *u64)` (`HRIGHT_RECV`) hands the word back and clears it
and the signal together, under the wait lock; it does not wait, and a bad
address takes nothing. `SYS_NOTIFY_CREATE` gives `HRIGHT_WAIT`,
`HRIGHT_SIGNAL`, `HRIGHT_RECV` and `HRIGHT_DUPLICATE`, unprivileged. The owner
gives away **signallers** (`OBJ_TYPE_SIGNALLER`): `SYS_NOTIFY_MINT(h, bits,
rights)` (`HRIGHT_RECV`; rights from `HRIGHT_SIGNAL | HRIGHT_DUPLICATE`) makes
one that may set those bits and no others (`E_ACCESS_DENIED`), so a server
that gives each client its own bit knows who signalled, as seL4's badged
capabilities tell it. A signaller holds the notification but no handle on it,
as a send handle holds its endpoint: once the notification's last handle
closes, a signal is `E_PEER_CLOSED`. Both travel in messages. Bits 0 is
`E_INVALID_ARGS` everywhere. Not yet: a take of some bits only, and a signal
from an interrupt (drivers, Phase 2), which the wait lock already allows.

*Memory objects, ABI 23 (Phase 1.3d):* a memory object (`OBJ_TYPE_MEM`)
owns pages, and a mapping is a view of one. `SYS_MEM_CREATE(size, flags)`
gives `HRIGHT_MAP`, `HRIGHT_MAP_WRITE`, `HRIGHT_MAP_EXEC`, `HRIGHT_INSPECT`
and `HRIGHT_DUPLICATE`; flags are 0. `SYS_VM_MAP`'s `object` is now such a
handle (`HRIGHT_MAP`, plus `HRIGHT_MAP_WRITE` or `HRIGHT_MAP_EXEC` for those
protections, else `E_ACCESS_DENIED`) with a page-aligned offset whose end
lies inside it (`E_OUT_OF_RANGE`), or `MOBJ_ANON` for a new object of the
mapping's own. Nothing is mapped at first: each page arrives on its first
touch, from ring 3 through the page fault, or from a kernel copy through the
pointer check, and is zeroed then. **Strict commit:** creating an object
charges its whole size to the job and reserves that many physical pages, so
running out is `E_NO_MEMORY` from `mem_create` or `vm_map`, never a fault
later; 256 pages stay back for the kernel. The object keeps its pages until
its last handle and mapping go. `OBJINFO_MEM` (`HRIGHT_INSPECT`) gives a
`mem_info`: the size and the bytes resident. Regions are in an AVL tree, and
`MMAP_MAX_REGIONS` is 256.

*Sealing, and memory objects in messages, ABI 24 (Phase 1.3e):* a memory
object's handle travels in messages, moved or copied with rights that only
shrink, and its commit stays charged to the job that made it. A receiver that
shares it with a process it does not trust needs to know the bytes will not
change after it has checked them, so an object can be **sealed**, as Linux
memfd's are.
`SYS_MEM_SEAL(h, seals)` needs `HRIGHT_SEAL`, which `SYS_MEM_CREATE` gives;
a seal binds every holder, the creator too, and is never taken off.
`MEM_SEAL_WRITE`: no writable mapping, now or later. The object counts its
writable mappings, so the seal is `E_BUSY` while one stands (unmap it, or let
the process that held it end), and once it is set a writable `SYS_VM_MAP` is
`E_ACCESS_DENIED` through any handle; reading and executable views stay. A
mapping is the only way into the pages (a kernel copy honours the caller's
mapping's protection), so the bytes are fixed. `MEM_SEAL_SEAL`: no more
seals; any later `SYS_MEM_SEAL` is `E_ACCESS_DENIED`. A refusal adds nothing.
Seals 0 or an unknown bit are `E_INVALID_ARGS`, before the handle is looked
up. `mem_info` gains `seals` (and `reserved`, 0), so the usual order is:
the sender fills a writable view, unmaps it, seals `WRITE | SEAL`, and moves
a handle with `HRIGHT_MAP | HRIGHT_INSPECT`; the receiver checks
`OBJINFO_MEM` before it reads. Not yet: seals on size (sizes are fixed
today), and a copy-on-write snapshot in place of a seal.

*Priority through calls, ABI 25 (Phase 1.3f):* threads have a level from
`PRIO_MIN` (1) to `PRIO_MAX` (15) in three classes: background (1-3), normal
(4-11, `PRIO_NORMAL` = 8 for a new thread) and real-time (12-15). The
scheduler runs the highest ready level, round-robin within it; a thread
made ready above the one running takes over at the next syscall's return
or, from an interrupt (a timer's wake, the keyboard), at once.
`SYS_THREAD_SET_PRIORITY(level)` sets the caller's own level: lowering is
never refused; out of range is `E_OUT_OF_RANGE`; above its job's ceiling, or
real-time without `GRANT_REALTIME` (in the OS baseline; the supervisor's
`"realtime"`), is `E_ACCESS_DENIED`. The ceiling is `job_limits.priority`,
the lowest one set up the chain (0: none of its own), shown in
`job_info.priority_limit`; a thread made in a job below `PRIO_NORMAL` starts
at its ceiling. `SYS_THREAD_PRIORITY()` gives the thread's own level in bits
0-7 and the level it runs at in bits 8-15. They differ while it serves a
call: a thread that holds a reply token runs at least at its caller's
level, and one whose endpoint has calls queued at least at the highest of
theirs (receive handles are shared, so every thread that has taken a call
from that endpoint is lifted). It is transitive: a server blocked calling
another server passes its level on, to a depth of 16 (XNU turnstiles,
`turnstile_update_inheritor_priority_chain`; NT's LPC gives only a wake
boost). The lift goes when the reply is sent, the token closes, the caller
is killed or the endpoint's last receive handle closes. Not yet: a lift
does not move with a token handed to another thread, and threads that call
each other in a ring keep each other lifted until one replies.

**Pipes, as built (1.4a, ABI 26):** `SYS_PIPE_CREATE(size, ends)` makes a
read end (`HRIGHT_READ`) and a write end (`HRIGHT_WRITE`), two objects of
`OBJ_TYPE_PIPE` over one ring of 512 bytes to 64 KiB (4 KiB by default)
charged to the caller's job: XNU's pipe pair (`bsd/kern/sys_pipe.c`), each
end counting its own handles. Bytes move through `SYS_FILE_READ` and
`SYS_FILE_WRITE`, which take a pipe end without `GRANT_DISK`: the handle's
right is the authority, and `HRIGHT_READ`/`HRIGHT_WRITE` are the bits a
file's `FOPEN_READ`/`FOPEN_WRITE` already are. A read returns what is there
and blocks only on an empty pipe; 0 is the end of the stream, once the
write end's last handle has gone. A write blocks until every byte is in,
and one of `PIPE_ATOMIC` (512) bytes or fewer goes in whole (POSIX
`PIPE_BUF`, 512 in XNU's `syslimits.h`; Haiku `VFS_FIFO_ATOMIC_WRITE_SIZE`).
With no reader left it is `E_PEER_CLOSED` (after some bytes, their count),
never a signal: XNU `pipe_write` and Serenity `FIFO::write` return `EPIPE`,
and Haiku's `fifo.cpp` sends `SIGPIPE` as well. Signals let a queue user
read or write without blocking: `SIGNAL_PIPE_READABLE` while bytes wait or
the writer has gone, `SIGNAL_PIPE_WRITABLE` while 512 bytes fit or the
reader has gone (XNU `pipe_select` asks the same `PIPE_BUF` of room), and
`SIGNAL_PIPE_PEER_CLOSED`. NT makes an anonymous pipe a named pipe with a
generated name (`CreatePipe`, `base/win32/client/pipe.c`); here it has no
name at all, so only a handle reaches it. Both ends travel in messages.

**Handles named at spawn, as built (1.4b, ABI 27):** `spawn_args.handles`
lists up to `SPAWN_HANDLES_MAX` (16) `spawn_handle` entries, each an
`ipc_handle` with a slot in place of its reserved word, and the child starts
with those and no others. NT inherits every handle marked `OBJ_INHERIT`
(`ObInitProcess`, `base/ntos/ob/obinit.c`, through `ExDupHandleTable`) and
Haiku every descriptor not marked close-on-exec (`vfs_exec_io_context`,
`src/system/kernel/fs/vfs.cpp`): both make a handle's reach depend on a flag
set somewhere else, long before. XNU's `posix_spawn` file actions with
`POSIX_SPAWN_CLOEXEC_DEFAULT` name each one instead, and `PSFA_DUP2` says
which descriptor it becomes in the child (`exec_handle_file_actions`,
`bsd/kern/kern_exec.c`); Fuchsia's `processargs` tags each handle in the
start message (from memory: not indexed). Here the slot is that number, and
the child asks for it with `SYS_ARGS_HANDLE(slot)`, which answers the
handle placed there or `E_NOT_FOUND`. Slots 0-2 are `ARGS_STDIN`,
`ARGS_STDOUT` and `ARGS_STDERR`; the X library's `puts`, `write` and `putc`
write to the `ARGS_STDOUT` handle when there is one, the console otherwise.
Each entry is moved or copied as in a message (`htab_take`'s checks and
codes), with two of its own: a slot past the last, or a count past 16, is
`E_OUT_OF_RANGE`, and a slot named twice `E_INVALID_ARGS`. The list is read
and checked before the image is (`htab_check`, taking nothing); the handles
are taken in `proc_start`, after verification and after the caller's
process handle is placed, so any refusal leaves every one in the caller's
table. Only running out of memory to grow the child's table, after the
take, closes the moved ones with the child. The argument page stays; §10's
start message replaces both later.

**Streams in the shell, as built (1.4c):** the shell is a file,
`/System/Programs/shell.xsex`, started by the executive with
`SYS_EXEC_PATH` and verified like any other. The X library reads input from
the `ARGS_STDIN` handle when there is one, a byte at a time, with no echo,
and the first read that returns 0 ends it; without one it reads keys. `run`
names the shell's own slots 0-2 for each program it starts, copied, so a
program writes where the shell writes. `run a | b` makes a pipe for each
`|`, moves its write end into the left program's slot 1 and its read end
into the right one's slot 0, and keeps neither: the right program sees the
end of its input when the left has gone, and the left gets `E_PEER_CLOSED`
if the right never started. Programs start left to right; the first that
will not start ends the line, its handles still the shell's, which closes
them.

**User threads, as built (1.5a, ABI 28):** `SYS_THREAD_CREATE(args)` starts
a thread in the caller's process at `args.entry`, with `arg0` in rdi and
`arg1` in rsi, and returns a thread handle (`HRIGHT_WAIT | HRIGHT_INSPECT |
HRIGHT_DUPLICATE`). The kernel makes its stack: `stack_size` bytes (0 is
`THREAD_USTACK_DEFAULT`, 64 KB; 16 KB to 1 MB, rounded to a page), an
anonymous memory object charged to the job like `vm_map`'s, mapped in the
mmap window with a guard page below it that is no page of the object, so
running off the end is a page fault (Haiku `create_thread_user_stack`).
`vm_unmap` refuses a stack (`E_ACCESS_DENIED`); it goes when its thread
ends, before the thread's handle is signalled, so a joiner sees the memory
back. Joining is a wait: `SIGNAL_THREAD_ENDED`, then `object_info`
`OBJINFO_THREAD` gives `tid`, `ended` (`THR_EXITED`, or `THR_WITH_PROCESS`
for a thread taken down with its process) and the code. `SYS_THREAD_EXIT`
ends one thread; the last thread out ends the process with its code.
`SYS_EXIT`, and a fault in any thread, end the whole process: each other
thread leaves at its next safe point, and the first note (exit or crash)
is the process's end. The X library has `thread_spawn(f, arg, stack)`,
`thread_join(h, deadline, &code)` and `thread_exit` (`os/std/thread.xfxn`),
and `time_now_ns`, `time_deadline_ms`, `time_sleep_ms` (`os/std/time.xfxn`);
the rest of the library is not thread-safe until the futex (1.5b).
Thread-local storage, names and CPU time are 1.5c.

**Futexes, as built (1.5b2, ABI 29):** `SYS_FUTEX_WAIT(word, expected,
deadline)` blocks while the 4-byte aligned `word` holds `expected`, until a
`SYS_FUTEX_WAKE(word, count)` on the same word, the deadline, or the
process's end (`E_OK`, `E_TIMED_OUT`, `E_CANCELED`); a word holding
something else is `E_SHOULD_WAIT` at once. The check and the queueing are
one step under the futex lock, `kobj_wait`'s pattern, so no wake falls
between them. A wake returns how many it woke, oldest first
(`FUTEX_WAKE_ALL` for every one), and takes each off the queue itself, so
a waiter whose deadline came at the same moment still returns `E_OK`. A
word is keyed by what holds it, not its address (`kernel/cpu/futex.c`): in
one of the process's mappings, by the memory object and the offset in it,
so two mappings of one object, in one process or two, are one word
(Serenity `get_futex_key`, XNU `ULK_XPROC`), with the waiter holding a
reference to the object; anywhere else (the image, the first thread's
stack), by the pid and the address (XNU `ULK_UADDR`). `SYS_THREAD_ID`
returns the caller's thread id, never 0 and below `FUTEX_WAITERS`. The
kernel gives the word no meaning; `os/std/sync.xfxn` does: a mutex word is
0 or its owner's id with `FUTEX_WAITERS` once a thread may sleep on it
(XNU's ulock; Drepper's mutex2), so only the owner unlocks it and priority
inheritance stays possible; `once_run`, and condition variables on a
sequence word (`cond_wait`, `cond_wait_until`, `cond_signal`,
`cond_broadcast`). From the first `thread_spawn`, the heap and the output
take a library lock; a program with one thread pays nothing for it. Lock
and unlock read the thread's id from its thread-local block (1.5c2). Not
done: robust mutexes (a thread that ends holding one leaves it held),
priority inheritance, requeue.

**Thread-local storage, names and CPU time, as built (1.5c2, ABI 30):**
the kernel holds each thread's FS base and loads it on every switch
(`switch_to` in `kernel/cpu/sched.c`, the one path the three switch sites
share, with `IA32_FS_BASE` written each time: ring 3 can change the base
behind the kernel's back by loading FS); it never reads the block, which is
userland's (Serenity `sys$archctl` and `tls_pointer` in `sys$create_thread`;
XNU `thread_set_tsd_base`). `SYS_THREAD_CREATE`'s `tls` is the new thread's
base from its first instruction, and `SYS_THREAD_SET_TLS(base)` sets the
caller's own (0xD0; a program's first thread starts with none). A base
outside the user half is `E_INVALID_ARGS` in both, where XNU's
`machine_thread_set_tsd_base` silently zeroes a non-canonical one; the
check is what keeps the value from a `wrmsr` that would fault in the kernel.
`SYS_THREAD_SET_NAME(name)` (0xD1) names the calling thread only, as XNU's
`pthread_setname_np` does (Haiku's `rename_thread` names any thread of the
team): up to `THREAD_NAME_MAX` - 1 bytes, NUL-terminated; empty, or no NUL
within `THREAD_NAME_MAX`, is `E_INVALID_ARGS`. A first thread is "proc", a
`SYS_THREAD_CREATE` one "thread". CPU time is charged at the switch from
the monotonic clock, as Serenity's `Thread::update_time_scheduled` does,
not sampled per tick as WRK's `KeUpdateRunTime`: a thread that blocks
within every tick is charged what it ran. One total, kernel time on the
thread's behalf and interrupts that arrived while it ran included (no
user/kernel split yet). `OBJINFO_THREAD` adds `cpu_ns` and `name`, read
from the live thread until it ends and from what the thread object kept
then. In X (`os/std/tls.xfxn`), a block's first word is its own address,
so `__tls_base()` finds it, and the second the thread's id, asked once; the
first thread's block is a global set at first use, and each `thread_spawn`
thread's is a page its creator maps, which the thread unmaps as it ends
(`thread_end`, which returning from the thread's function goes through).

**Randomness, as built (1.7b, ABI 32):** `SYS_RANDOM_READ(buf, len)`
(0xE0, the range 0xE0-0xEF) needs no grant and never blocks: up to
`RANDOM_READ_MAX` (256) bytes of the kernel's generator, or
`E_SHOULD_WAIT` with nothing written while it is unseeded, where Linux's
`getrandom` would block until it is. A program that must have bytes
retries; none may treat a refusal as "use something else". The generator,
its sources and why there is no fallback: `security/CX_RANDOM.md`.

**Streams and files:**
`pipe_create(size)`, `io_read(h, buf, offset)`, `io_write(h, buf, offset)`
(pipes ignore the offset), `io_seek`, `fs_open_at(dir, path, flags, rights)`,
`fs_create_at`, `fs_unlink_at`, `fs_rename_at(dir, path, dir2, path2)`,
`fs_mkdir_at`, `file_stat`, `file_set_size`, `file_sync`, `dir_read`,
`file_lock`, `file_unlock`.

**Drivers** (Phase 2, `kernel/CX_DRIVERS.md`). **Built (2.2, ABI 33),**
0xF0-0xF5: `device_info(id, *device_desc)` and `device_open(id)` (both
`GRANT_DRIVER`; a device handle with `HRIGHT_BAR`, `HRIGHT_IRQ`,
`HRIGHT_DMA`), `device_bar(dev, index)` (a memory object over that BAR's
registers, mapped uncached), `device_irq(dev)` (an interrupt handle, by MSI;
waiting for `SIGNAL_IRQ_FIRED` waits for the interrupt), `irq_ack(irq)` (the
count since the last, and the signal cleared), `dma_alloc(dev, size, *phys)`
(a memory object of one run below 4 GB, with its physical address; let go
while the device is open, its pages wait for bus mastering to go off). Each
call's errors are in `abi/kernel.xfil`. Still to come: `ioport_bind`, the
line interrupts (ACPI, `kernel/CX_DRIVERS.md` §5), IOMMU-bounded DMA.

**System:**
`random_read`, `log_write` (to the kernel log, replacing `SYS_CONSOLE_WRITE`),
`power_set(resource, state)`, `system_info(topic, buf)`.

The x86-32 kernel has a first step towards `log_write`: a process started with
`SPAWN_BACKGROUND` (the supervisor, and every service through it) has its
`SYS_CONSOLE_WRITE` turned into log lines, and `SYS_LOG_READ` reads the ring
back (the shell's `log`). Once the executive runs, kernel lines below ERR stop
going to the screen as well.

**Retired:** the `SYS_FB_*` calls (the display server draws, into memory objects);
`SYS_INPUT_READ`, `SYS_INPUT_POLL` and `SYS_MOUSE_READ` (the input driver sends events to the
display server, which routes them to the focused window); `SYS_GETPID` and
`SYS_GETUID` (`object_info` on the process handle, or the system page);
`SYS_ARGS` and `USER_ARGS_BASE` (the start message, §10); `SYS_EXEC_PATH`
(spawn takes a file handle); every `*_OP` multiplexer.

## 8. The system page

Mapped read-only in every process at an address the loader picks.

- The syscall stubs, the only code the kernel accepts `syscall` from.
- Clock data under a sequence counter (TSC scale and offset), so reading
  either clock costs no kernel entry.
- The CPU feature table (`kernel/CX_KERNEL_PLAN.md` §2.3), the page size, the
  ABI hash.
- Thread-local data is reached through `FS_BASE`, not the system page.

## 9. One definition for everything

Syscalls and service interfaces are written in one small interface language,
**X Format Interface Language**, in `.xfil` files (decided 2026-10-16), parsed
by the DevKit:

```
xfil 1
library cx.display
domain system

interface Window {
    set_title(title: string[256]) -> ()
    resize(width: u32, height: u32) -> result<(), Error>
    attach_buffer(buffer: handle<memory, read | map>) -> ()
    event closed()
}
```

### 9.1 The header decides the domain

The extension is always `.xfil`: under the naming formula, `F` is the source
domain, the same for every source file (`.xfxn` does not say whether X Native
code is for the kernel or an app either). **Whose an interface is lives in the
file's header**, the rule CXOS already applies to executables: the extension is
a hint, the header decides (`formats/CX_FILE_TYPES.md` §1).

Every `.xfil` file starts with three lines:

| Line | Meaning |
|---|---|
| `xfil 1` | the language version, so the generator can refuse a file it does not understand |
| `library <name>` | the namespace, reverse-dotted; each library is owned by one signing key |
| `domain <tier>` | whose the interface is, using the executable ladder's tiers |

The domain changes what is generated and what is enforced:

| Domain | Mirrors | Who serves it | Generated | Enforced |
|---|---|---|---|---|
| `kernel` | `.xkex` | the kernel | syscall numbers, the C dispatch table and argument decoding, the system-page stubs, X Native wrappers | Only the platform tree may contain one; there is exactly one (`cx.kernel`) |
| `boot` | `.xbex` | the loader | `cxk_boot.h` (CXBI) and its X and C# views | Only the platform tree; fixed layout, no messages |
| `os` | `.xoex` | the executive | IPC stubs | Served only by the platform-signed executive (the broker itself) |
| `system` | `.xsex` | OS-owned services: display, network, files, audio | IPC stubs | The broker registers a server for a `system` interface only if its image is a platform-signed `.xsex` |
| `user` | `.xuex` | any app, for other apps (plugins, sharing) | IPC stubs | The library name must sit under its publisher's namespace, and only that publisher's key may serve it |

A file holds one library and one domain. Mixing kernel and user interfaces in
one file would make every review and every generator decide per item; one
domain per file keeps the boundary visible in the file list.

### 9.2 Interfaces in the executable

The generator also records, for each program, the interfaces it **serves** and
the interfaces it **uses**: library, interface, domain and a hash of the
definition. `cxk build` writes this list into the CXEX image as a section
covered by the signature.

- **The loader** refuses an image that claims to serve an interface above its
  own tier (a `.xuex` serving a `system` interface).
- **The broker** compares hashes when it connects a client to a server; a
  mismatch is a clear "built against a different interface" error instead of
  `E_PROTOCOL` at the first call.
- **The Process Manager and the install screen** show what an app talks to
  before it runs, read from the signed list.

The ABI hash of §5 is this hash for the `kernel` library.

### 9.3 Bindings

- **X Native** (`.xfxn`) is the main client and server language: the
  generator writes `.xfxn` stubs. The generated prelude, `abi.x` today, becomes
  `abi.xfxn`, which also fixes the naming inconsistency recorded in
  `devkit/CX_DEVKIT_DESIGN.md` §3.
- **The kernel** (`kernel/`, C) gets the C side of the `kernel` domain: the
  dispatch table, argument structures and decoders. It never links a
  service's stubs.
- **C# (the DevKit)** gets the constants, structures and the trace decoder.
  The generator lives in `cxk`, so a stale `cxk` generates stale files;
  `check-abi` compares them with the committed ones and fails by name, as it
  does today.

### 9.4 Rules

- **Types:** fixed-width integers, `bool`, enums, bit sets, bounded strings and
  arrays, structures, `result<T, E>`, and handles with their object type and
  the rights they must carry.
- **Generated:** the C header and kernel dispatch table, X client stubs and
  server dispatch, the C# prelude, the trace decoder, the reference pages.
  `check-abi` becomes: the generated files match the committed ones.
- Generated decoders validate every message (lengths, enums, UTF-8, handle
  types and rights) before server code sees it. A malformed message is
  `E_PROTOCOL` and never reaches a handler.
- Supersedes the rule that `cxk_abi.h` and `AbiPrelude.cs` change in one
  commit: both are generated from the same file.

### 9.5 As built (roadmap steps 6a1, 6a2a, 6a2b, 6a2c, 6a2d, 6a3a, 6a3b, 6a3c)

The `kernel` domain is generated; the other domains, and `interface` blocks
with their messages, are settled when IPC v3 needs them (Phase 1). The source
is `abi/kernel.xfil` (`library cx.kernel`), which describes the ABI as it
stands (no multiplexers since 6a2c; sizes and offsets `u64` since 6a2d). `cxk abi generate` writes
`abi/cxk_abi.h` from it, and since 6a2a the kernel's dispatch side as well:
`kernel/cpu/systable.h` (one handler prototype per syscall, named after it:
`SYS_FILE_READ` is `syscall_file_read`) and `kernel/cpu/systable.c` (a decoder per
syscall, giving each argument register its declared type, and the table,
indexed by number). `syscall_dispatch` takes the number and all five argument
registers from either gate at the register width (`uintptr_t`), refuses a number past the table or in one of its
holes with `E_NOT_SUPPORTED`, and the recording point keeps the last entry's
registers. `CXEX.Lang` embeds the `.xfil`, and the X prelude's constants,
structures and plain syscall wrappers come from the embedded copy
(`CXEX.Lang/Abi/Xfil*.cs`). `cxk check-abi` fails while any committed
generated file is not exactly what the `.xfil` beside it generates, or while
`cxk` was built from a different `.xfil`.

The language is line-oriented: one declaration, member or field per line.

```
xfil 1
library cx.kernel
domain kernel

/// documentation, carried into the generated files
// a comment that stays in the .xfil
const NAME: u32 = 0x10u              /// trailing note; u32, i32 or u64 (to 2^63-1)
const BOTH: u32 = A | B              /// a literal, or an OR of earlier constants
enum mode {                          /// u32 constants; every value written out
    MODE_A = 0
}
struct file_stat {                   /// u8..u64, i8..i64, char[N], T[N]
    id: u32
    name: char[FILE_NAME_MAX]
}
syscall SYS_CLOCK = 0x04 fn clock_read(c: *clock_info) -> i32
syscall SYS_EXAMPLE = 0x3F0 (op: u32, ms: u32) -> i32   /// no plain wrapper
```

- Documentation lines directly above an item belong to it; a block followed
  by a blank line stands on its own (a section heading). Text that would end
  a C comment is refused.
- Values keep the tokens they were written with in the header (`0x10u` stays
  unsigned, `-1` becomes `(-1)`), so the kernel compiles to the same bytes.
- The parser computes each structure's layout and refuses implicit padding,
  inside or at the end; the header asserts every size it computed. A
  structure field is never a pointer.
- Every syscall declares its arguments, since the dispatch table decodes
  them; `fn name` adds a plain X wrapper. An argument is `u32`, `i32`, `u64`,
  `i64` or a pointer (`*u8`, `*u32`, `*u64`, `*struct`), and a syscall returns
  `i32` or `void`. Arguments are counted in x86-32 registers, at most five: a
  `u64` or `i64` takes two, low then high, so `(h, start: u64, len: u64)` fits
  and three `u64`s do not. Its name starts with `SYS_`, its number is its own
  and at most `0x3FF`. The prelude is generated per target (step 6d1a,
  `cxk prelude --target`). On x86-32 a wrapper passes a `u32` as it is, a
  `u64` as `x as u32, (x >> 32) as u32`, anything else through `as u32`; on
  x86-64 a `u64`, an `i64` and a pointer go whole, anything else as on x86-32. A decoder reads the registers as `uintptr_t` and casts each
  to its parameter's C type; one with a wide parameter is written twice, `#if
  SYSCALL_PAIRS` joining the pair on x86-32 and taking one register on x86-64.
  The kernel receives a pointer as a `uint64_t` user address on every target (ABI 12). Wrappers come out in file order, and
  since every prelude function is compiled into every program, so do the
  programs' bytes.
- Every refusal names its line. Nothing is skipped: a generator that dropped
  what it could not read would drop ABI surface.

Step 6a2c retires the multiplexers a family at a time, each family an ABI
version of its own. A call keeps its argument structure only where its
arguments do not fit in registers; the `op` field and the outputs of other
operations leave it.

- **Memory** (`CXK_ABI_VERSION` 5): `SYS_MEM_OP` becomes `SYS_VM_MAP`
  (0x80, `*vm_map_args`: object, 64-bit offset, length, hint, protection and
  flags in, `addr` and `granted` out), `SYS_VM_UNMAP` (0x81, `addr, length`)
  and `SYS_VM_INFO` (0x82, `*vm_usage`). The object and offset stay until
  memory objects replace them, so an unknown object or a non-zero offset is
  still refused.
- **Power and input** (`CXK_ABI_VERSION` 6): `SYS_POWER`'s op becomes the
  number: `SYS_POWER_REBOOT` (0x90), `SYS_POWER_SHUTDOWN` (0x91) and
  `SYS_POWER_SLEEP` (0x92, `ms`), each behind `GRANT_POWER` and returning
  only when refused (sleep: after it). `SYS_INPUT_READ`'s flag becomes the
  number: `SYS_INPUT_READ` (0x20) blocks for a key, `SYS_INPUT_POLL` (0x22)
  answers 0 when none waits. Every call has its plain wrapper now, so the
  prelude's `reboot`, `shutdown`, `sleep`, `input_read` and `input_poll` are
  generated; `reboot` and `shutdown` return the refusal rather than `void`.
- **Framebuffer** (`CXK_ABI_VERSION` 7): `SYS_FB_OP` and `fb_op_args` go;
  each op is its own number, its arguments in registers: `SYS_FB_INFO`
  (0x40, `*fb_geometry` out), `SYS_FB_CLEAR` (0x41), `SYS_FB_FILL_RECT`
  (0x42), `SYS_FB_PUT_PIXEL` (0x43), `SYS_FB_DRAW_LINE` (0x44),
  `SYS_FB_DRAW_TEXT` (0x45, `x, y, text, fg, bg`, the characters drawn) and
  `SYS_FB_SET_FONT` (0x46, a name). One `GRANT_FRAMEBUFFER` gate; each
  answers `E_NOT_FOUND` with no framebuffer. `os/std/gfx.xfxn` calls the
  generated wrappers.
- **The screen** (`CXK_ABI_VERSION` 34, step 2.3): `SYS_SCREEN_OPEN` (0x47,
  `*screen_info` out, the same gate) returns a memory-object handle over the
  screen (`HRIGHT_MAP`, `MAP_WRITE`, `INSPECT`, `DUPLICATE`; never
  executable), mapped write-combining. One holder: `E_BUSY` while it is
  held or after a panic took it. Its last reference gives it back. While it
  is held the calls above draw into the kernel's copy only.
- **Input as a handle** (`CXK_ABI_VERSION` 35, step 2.4): `SYS_INPUT_OPEN`
  (0x48, `GRANT_INPUT`) returns the one input handle (`HRIGHT_READ`,
  `HRIGHT_WAIT`; `E_BUSY` while held; not transferable, so an IPC move or a
  spawn slot refuses it). `SYS_INPUT_EVENTS` (0x49, `h, *input_event, count`)
  takes up to `INPUT_EVENTS_MAX`, 0 if none; `SIGNAL_INPUT_READY` says there
  are some. While it is held `SYS_INPUT_READ`, `SYS_INPUT_POLL` and
  `SYS_MOUSE_READ` return `E_BUSY`.
- **Key events with codes** (`CXK_ABI_VERSION` 41, step 2.8a2): an
  `INPUT_EVENT_KEY` is a press or a release: `code` a USB HID usage
  (`KC_*`), `ch` the code point it types under the kernel's US layout or 0,
  `mods` the `KEYMOD_*` held and locked with `KEYEV_RELEASE` or
  `KEYEV_REPEAT`. `input_event` is `{kind, code, x, y, dx, dy, buttons,
  mods, ch, reserved}`, 40 bytes since ABI 45 (2.8c5d1): a pointer event's
  `dx`, `dy` are the mouse's movement since the last one, held to nothing
  and summed when unread events are merged, so that the display server
  moves its own pointer at the user's speed; `x`, `y` stay the kernel's
  position, held to the screen. Ctrl+Alt+Delete is the attention and no event.
  With the handle not held, presses still reach `SYS_INPUT_READ` as one
  byte each, as before (the console's codes). Why, and what Serenity does:
  `system/CX_TOOLKIT.md` §7.
- **The screen's mode** (`CXK_ABI_VERSION` 37, step 2.7a): `SYS_SCREEN_MODE`
  (0xF6, `h, *screen_info`) is how a display driver in a process says it has
  set another mode. `h` is a device handle with `HRIGHT_BAR` whose device has
  the screen in one of its BARs (`E_NOT_SUPPORTED` otherwise); `width`,
  `height`, `pitch` and `format` are read. The kernel cannot see the
  hardware's mode and takes the driver's word for it, checking only that the
  mode is safe to draw to: a known format, at least `SCREEN_WIDTH_MIN` by
  `SCREEN_HEIGHT_MIN`, a pitch of whole pixels no shorter than a row
  (`E_INVALID_ARGS`), and all of it inside the BAR and `SCREEN_BYTES_MAX`
  (`E_OUT_OF_RANGE`). `E_BUSY` while the screen is held or a panic has it.
  On success the console is cleared and laid out again, and
  `SYS_SCREEN_OPEN` gives the new screen. The executive is started with
  `GRANT_DRIVER` beside its baseline and gives it to the shell alone, whose
  `run +driver` passes it on.
- **A device's configuration space** (`CXK_ABI_VERSION` 38, step 2.7b):
  `SYS_DEVICE_CONFIG` (0xF7, `h, offset, *buf, len`) copies bytes of the
  device's first 256 of PCI configuration space to the caller. `h` is a device
  handle with `HRIGHT_BAR`. Read only: a driver that could write the command
  register or a BAR could move its device over someone else's memory.
  `E_INVALID_ARGS` for no bytes, `E_OUT_OF_RANGE` past `DEVICE_CONFIG_BYTES`,
  `E_BAD_ADDRESS` for the buffer.
- **What is running, to read** (`CXK_ABI_VERSION` 39, step 2.7c):
  `SYS_PROCESS_QUERY` (0x78, `from, *process_stat`) fills in the first process
  with a pid at or after `from` that has not ended, or answers `E_NOT_FOUND`;
  a walk asks again from the answer's pid + 1. It needs `GRANT_INSPECT`, a new
  grant in no baseline, which also reads the device tree (`SYS_DEVICE_INFO`)
  without `GRANT_DRIVER`. **No handle comes of either call**, so the grant
  ends, waits for and opens nothing: seeing a process is not authority over
  it, which stays with the handle its starter holds. This is NT's
  `NtQuerySystemInformation(SystemProcessInformation)` (WRK
  `base/ntos/ex/sysinfo.c`), a snapshot by value, behind a grant instead of
  open to all; Zircon's way, enumeration through a handle on the root job,
  would have made the Process Manager a holder of authority over everything
  it lists. A `process_stat` carries the pid and the pid that started it,
  live threads, open handles, memory in use and its quota, the CPU time of
  all its threads (ended ones included), its grants, trust and signer, its
  job's kernel id, and its name: the file's, as the kernel read it from the
  directory at `SYS_EXEC_PATH`, never what the program says of itself (empty
  for `SYS_SPAWN`, which is given bytes). `device_desc` gains `driver`, the
  name of the kernel driver bound to the node. Each field is read at its own
  moment: the list is for a person, and nothing is held still for it.
- **A process's own process_info** (`CXK_ABI_VERSION` 42, step 2.8c5a2a):
  `SYS_PROCESS_SELF` (0x79) returns a handle on the caller's own process
  with `HRIGHT_INSPECT` alone, a new one each call, so a program can read
  `OBJINFO_PROCESS` about itself: chiefly its trust and signer, which until
  now only its starter could see. Settings' Security page names the
  platform's key by its own signer. No grant: it tells the process nothing
  about anyone else. Without `HRIGHT_WAIT`, `HRIGHT_KILL`, `HRIGHT_STOP` or
  `HRIGHT_DUPLICATE` it can neither wait for, end, stop nor hand on more of
  itself. The handle holds a reference on the process whose table holds it;
  the table is closed when the last thread goes, so the loop ends with it.
  Zircon's `zx_process_self()` is a handle given at start; NT's
  `GetCurrentProcess()` is a pseudo-handle with every right. A call that
  mints a narrow one avoids both a slot every process pays for and a
  value every handle-taking call must special-case.
- **What the system is** (`CXK_ABI_VERSION` 43, step 2.8c5a2b):
  `SYS_SYSTEM_QUERY` (0x98) fills a `system_info`: the platform release and
  its name and the kernel's version (from `versions.json`, through the
  generated `cxk_version.h`), the ABI the kernel keeps, how many CPUs run,
  the processor's vendor, brand string, family, model and stepping (through
  `arch_cpu_identity`, so generic code reads no CPUID), and the bytes of RAM
  the kernel manages and how many are free. Settings' About page shows it
  and "Copy system info" copies it. No grant: none of it is anyone's, as
  Haiku's `get_system_info()` asks none; XNU's `host_info()` needs only the
  host port every task holds. Built whole in kernel memory and copied out
  once, so a bad address writes nothing. Its number sits in the power
  group (now "power and the system", 0x90-0x9F); the power calls keep
  `GRANT_POWER`.
- **The display mode at the next boot** (`CXK_ABI_VERSION` 44, step
  2.8c5c1): `SYS_BOOT_MODE` (0x99). `BOOTMODE_QUERY` fills a
  `boot_mode_info` for anyone: this boot's mode, the record the loader reads
  (state, the mode stored, the one a trial goes back to), what this boot
  found, and the modes the firmware offers as the loader listed them (CXBI
  3). `BOOTMODE_STORE` and `BOOTMODE_KEEP` change the record and write it
  before they return; they are for **platform-signed** programs, the first
  kernel call gated on the caller's signer rather than a grant: the mode
  decides whether the next boot shows anything at all, and Settings, which
  stores it, holds no grant that fits (the display server's appearance
  calls are gated the same way, `DS_OP_APPEARANCE`). The trial is
  `system/CX_DISPLAY.md` §8.
- **The keyboard layout in force** (`CXK_ABI_VERSION` 46, step 2.8c5d3b):
  `SYS_KEYBOARD_LAYOUT` (0x9A). `KBLAYOUT_QUERY` gives the name in force,
  for anyone; `KBLAYOUT_SET` names a file in `/System/Keyboard`, which the
  kernel reads and checks whole before it replaces the layout between two
  keys (`drivers/input/keylayout.c`), for **platform-signed** programs
  only, as `SYS_BOOT_MODE`'s stores are: which character every key types
  is everybody's input. The display server sets the one the user chose
  (`input.xuco`'s `layout`). A name, not a table, crosses the call, so the
  kernel reads only its own system volume: Serenity's `sys$setkeymap`
  takes the whole map from user space and checks it there
  (`Kernel/Syscalls/keymap.cpp`); here the file the kernel reads is the
  check's only input.
- **The Phase 2 review's two mediums** (`CXK_ABI_VERSION` 40, review
  2026-11-11): no layout changes, two meanings. `SYS_INPUT_OPEN` needs
  `GRANT_FRAMEBUFFER` beside `GRANT_INPUT`. Every foreground `run` program
  holds `GRANT_INPUT`, and the handle carries the secure attention key, so
  once the display server had ended any of them could take the key the
  trusted UI is reached by. A program given the screen could already paint a
  fake one, so the screen's grant is the right one to require. `SYS_DEVICE_OPEN`
  is `E_NOT_SUPPORTED` for a bridge (class 0x06, or a header other than type
  0): the BAR probe would have closed its windows for a moment, and closing
  the device would have turned off its bus mastering, which gates the DMA of
  everything behind it. `SYS_DEVICE_BAR` is `E_NOT_FOUND` for a BAR whose
  base is 0, which the firmware never placed.
- **The attention event and the signer** (`CXK_ABI_VERSION` 36, step 2.6):
  `INPUT_EVENT_ATTENTION` is Ctrl+Alt+Del, held in a flag beside the ring and
  returned first by `SYS_INPUT_EVENTS`; presses not yet read are one event.
  `process_info` gains `signer` (first 8 bytes of the SHA-256 of the key that
  verified the image, 0 for none) and `trust` (`PROC_TRUST_UNSIGNED`,
  `_UNVERIFIED`, `_PUBLISHER`, `_PLATFORM`): what verification found, set
  before the process runs and never again.
- **Leases** (`CXK_ABI_VERSION` 35, step 2.4): `SYS_MEM_LEND` (0x85, a memory
  handle with `HRIGHT_SEAL`) returns a lease with no rights: `E_BUSY` while the
  object has a writable mapping or is already lent, `E_NOT_SUPPORTED` unless
  anonymous. While the lease lives, mapping the object writable is `E_BUSY`. It
  can be moved by IPC, not duplicated; its last reference ends it.
  `SYS_MEM_LEASE_CHECK` (0x86, `lease, mem`) is `E_OK` when that lease is on
  that object, `E_INVALID_ARGS` when it is not.
- **Network** (`CXK_ABI_VERSION` 8): `SYS_NET_OP`, `net_op_args` and
  `NET_OP_*` go. `SYS_NET_STATUS` (0x50), `SYS_NET_MAC` (0x51, `buf, len`),
  `SYS_NET_GET_CONFIG` (0x52, `*net_ip_config` out, which replaces the u32[4]
  buffer), one call per field for what `NET_OP_SET_IP`'s selector chose:
  `SYS_NET_SET_IP`, `_MASK`, `_GATEWAY`, `_DNS` (0x53-0x56), then
  `SYS_NET_PING` (0x57, `dst, seq, *rtt`), `SYS_NET_SEND` (0x58) and
  `SYS_NET_RECV` (0x59). One `GRANT_NET` gate. The `.xfil` now takes a pointer
  to an integer type (`*u32`) as well as to `u8` or a structure.
  `os/std/net.xfxn` keeps only its conveniences over the generated wrappers.
- **Files** (`CXK_ABI_VERSION` 9): `SYS_FILE_OP`, `file_op_args` and
  `FILE_OP_*` go. Eighteen calls did not fit 0x60-0x6F, so files move to a
  32-number block, 0xA0-0xBF, in the old op order: `SYS_FILE_OPEN` (0xA0,
  `path, flags`), `_CLOSE`, `_READ` and `_WRITE` (`h, buf, n`), `_SEEK` (`h,
  off, origin`), `_TELL`, `_TRUNCATE` (`h, size`), `_STAT` (`path, *file_stat`),
  `_FSTAT`, `_READDIR` (`path, index, *file_stat`), `_MKDIR`, `_UNLINK`,
  `_RENAME` (`path, newname`), `_CHDIR`, `_GETCWD` (`buf, cap`), `_SYNC`,
  `_LOCK` (`h, start, len, mode`) and `_UNLOCK` (0xB1, `h, start, len`). Every
  argument fits in registers, so no structure is left. One `GRANT_DISK` gate.
  The wrappers take the names `os/std/file.xfxn` had (`file_open`, `stat`,
  `dir_entry`, `file_lock_range` ...), so no caller changed; the file keeps
  only its conveniences. With this family the multiplexers are gone.

Step 6a2d (`CXK_ABI_VERSION` 10) makes every size and offset a `u64`; an
address stays `u32` until step 6b, and so do counts, indices and times (time
is a step of its own).

- **Arguments:** `console_write`'s `len`, `net_mac`'s and `net_send`'s `len`,
  `net_recv`'s `cap` (cut to 65535, more than any frame), `vm_unmap`'s
  `length`, `file_read`/`file_write`'s `n`, `file_truncate`'s `size`,
  `getcwd`'s `cap` and `file_unlock_range`'s `start, len`. A length past what
  the call can take is `E_OUT_OF_RANGE`, never cut to its low half.
- **Results:** a result is still an `i32`, so `file_seek` (`h, off: i64,
  origin, *u64`) and `file_tell` (`h, *u64`) return `E_OK` and write the
  position out; a bad pointer is refused before the offset moves. One read or
  write moves at most 2 GB - 1 bytes (`n` is cut to that) because its count
  is the result.
- **`SYS_FILE_LOCK`** (`h, *file_lock_args`): `h`, two `u64`s and a mode are
  six x86-32 registers, so the range goes in a structure. The generated wrapper
  is `file_lock_raw`; `os/std/file.xfxn` keeps `file_lock_range(h, start, len,
  mode)` over it.
- **Structures:** every length field is `u64` and leads its structure, so
  nothing is padded: `spawn_args` (`image_len`, `args_len`),
  `object_info_args` (`cap`), `ipc_call_args` (`req_len`, `reply_cap`),
  `ipc_recv_args` (`cap`), `ipc_reply_args` (`len`), `vm_map_args` (`offset`
  as one `u64`, `length`, `granted`), `vm_usage` and `file_stat.size`. Where
  the fields left a hole, a `reserved` field fills it, and a non-zero one is
  `E_INVALID_ARGS`, so it can be given a meaning later.
- **The kernel:** the 2 GB cap is gone. An open file's offset and its lock
  ranges are `uint64_t`, bounded by `INT64_MAX`; a write past it, a seek
  before 0 and a truncate or lock past it are `E_OUT_OF_RANGE`.

Step 6a3a records the ABI hash of §5 in every image. The hash is SHA-256 of
the `.xfil`'s definition: each line loses everything from its first `//`
(documentation included), whitespace runs become one space, and empty lines
go (`XfilParser.CanonicalText`). Rewording a comment leaves the hash alone,
and any change to a name, number, type or field changes it.

- **Generated:** `cxk abi generate` writes it into `cxk_abi.h` as
  `CXK_ABI_HASH`, a 32-byte initializer. The DevKit stamps the hash of its
  embedded `.xfil`, which `check-abi` already holds to the tree's.
- **The container:** CXEX format 2. The header is 88 bytes: the 56 bytes of
  fields as before (`phys_base` stays at 48 for the boot loader), then the
  hash at offset 56. The section table follows at 88. The writer refuses a
  layout without all 32 bytes.
- **The loader:** with `REQUIRE_ABI_MATCH` (required since the loader first
  checked compatibility), it compares `abi_version` first and then the hash.
  The same version over a different definition is `CXEX_LOAD_BAD_ABI_HASH`,
  so an ABI edited without a version bump is still refused. `abi_version`
  stays because a number is what an error message can show.

Step 6a3b puts every call through the system page of §8 (`CXK_ABI_VERSION`
11, which adds `SYSPAGE_STUB_SIZE`).

- **The page:** one stub per syscall, 16 bytes apart; stub n is
  `mov eax, n; int 0x80; ret` (`syscall` on x86-64), and a number with no
  syscall is int3 throughout. Each process gets its own copy, mapped
  read-only and executable and charged to its quota like the stack
  (`kernel/cpu/syspage.c`). It sits under the stack's guard page,
  `0xBFFBD000` today; the loader refuses an image section above
  `USER_IMAGE_END` (`0xBFF00000`), so nothing is mapped over the stubs, the
  stack or the arguments.
- **Entry:** ring 3 starts with every register zero but the base: `esi` on
  x86-32, `rsi` on x86-64 (x86-32 used to start with the kernel's registers).
- **The compilers:** `_start` keeps the base in `__cx_sysbase` before its
  prologue, and `__syscall(n, ...)` loads the arguments as before, then
  `shl $4, %eax; add __cx_sysbase, %eax; call *%eax`. A program built
  without the prelude is not a CXK program (the compiler's Linux host layer),
  and keeps `int $0x80`: `--no-prelude` in both compilers turns it off.
- **The C program** (`executive.c`) saves `esi` in a naked
  `_start` and calls `sysbase + n * SYSPAGE_STUB_SIZE`.
- The gate still accepted `int 0x80` from anywhere until 6a3c.

Step 6a3c makes the stubs the only way in (no ABI change).

- **The check:** the gate's first step, before the call is counted or
  dispatched, is `syscall_check_origin(num, ip)` (`kernel/cpu/usermode.c`).
  `ip` is the return address the CPU recorded, the `int 0x80` frame's EIP
  or the `rcx` that `syscall` loads, so ring 3 cannot forge it. It must be
  `SYSPAGE_VIRT + num * SYSPAGE_STUB_SIZE + 7`, the `ret` after the trap in
  that number's stub (`arch_syscall_stub_ret`), and the number is bounded by
  the table first, so a product that wraps cannot name a real stub. A trap
  from anywhere else is refused, and so is a jump into a stub's trap with
  another number in `eax`.
- **A refusal** ends the process the way a fault does: logged, noted for the
  crash area, and back out of `enter_usermode` with `USERMODE_FAULTED`. It is
  counted apart (`syscall_refused_count`), and it never reaches the recording
  point or the trap witness.
- **The kernel's own ring-3 helpers** (`process_create_ring3`,
  `usermode_run_blob`) share the kernel's address space and run in it
  several at once, so its system page is counted: the first to enter ring 3
  maps it, the last to leave unmaps it, and the space's user half is empty
  between runs, as x86-64 requires. A process with a space of its own maps its
  own (`spawn.c`, the x86-64 arch tests). Every test routine calls through the
  stubs and ends in `ud2`.
- **Tests:** `usermode_syspage_test` runs a direct `SYS_EXIT`, a `SYS_GETPID`
  through the `SYS_EXIT` stub's trap, and the same with `0x10000000`; each
  must be refused, with nothing dispatched.

When the `.xfil` replaced the hand-written header, the header it generated
matched the old one in every constant, structure and field type, and every
kernel and program built from it, both kernels included, came out
byte-identical.

## 10. Starting a process

`process_spawn` takes the program as a **file handle or memory object**, the
job to run in, the handles to pass (each named; nothing is inherited), and the
capabilities, attenuated against the caller's as today. It returns a process
handle and a thread handle.

The new process starts with one handle in a register: a channel holding its
**start message**, with its arguments, environment, and the named handles it
was given (its directory handles, standard input, output and error, and the
broker channel). The fixed argument page goes away. Fuchsia's `processargs`
works this way.

**Finding services:** a program asks the broker (the executive) for a service
by interface name. The broker checks policy and returns a send handle,
optionally with a badge identifying the caller. This is today's broker,
generalised.

## 11. IPC messages

- **A message** is a header (interface, method ordinal, flags), up to 64 KiB of
  bytes, and up to 16 handles carried beside the bytes, never inside them.
  Larger data goes in a memory object, sealed when the receiver must be able
  to trust it (`kernel/CX_KERNEL_PLAN.md` §6).
- **One copy.** When the receiver is already waiting, the kernel copies
  straight from the sender's buffer into the receiver's; otherwise into a
  kernel buffer charged to the sender's job.
- **Handles move** by default; a copy needs the duplicate right, and rights
  can only shrink in transit (XNU `ipc_kmsg_copyin_port_descriptor`). Built
  (ABI 21, §7).
- **Reply tokens, badges, several calls in flight, priority passed through
  calls:** as in `kernel/CX_KERNEL_PLAN.md` §6. All four are built
  (ABI 20; priority, ABI 25; §7).
- **Transport errors are syscall results** (`E_PEER_CLOSED`, `E_TIMED_OUT`);
  **application errors are part of the reply type** (`result<T, E>`).
- **Events** (`event closed()` above) are one-way messages from server to
  client.
- Later, for speed: messages of a few words passed in registers (L4, seL4).

## 12. Order

| When | Work |
|---|---|
| Phase 0.1 | Handle table with rights and generations; `handle_close`, `handle_duplicate`, `object_info`; the error list |
| Phase 0.5 | `syscall` entry, `swapgs`, the per-CPU stack, SMAP where present |
| Phase 0.6 | **The ABI break.** Every program is rebuilt for x86-64 here anyway, so the new numbering, widths, the system page, the `.xfil` generator and the ABI hash land together |
| Phase 1 | Waiting, timers, IPC v3, pipes, threads, futex, jobs, `process_spawn` with the start message, the broker by interface name |
| Phase 2 | Driver syscalls; the display server and input service; `FB_OP` and the input syscalls removed |

## 13. Open questions

- Settled 2026-10-16: the network stack is a user-space service
  (`system/CX_NETWORK.md`); CXFS stays in the kernel and foreign filesystems
  run in user space (`system/CX_FILESYSTEM.md` §6).
- The `.xfil` syntax for the `kernel` domain is settled (§9.5, step 6a1).
  The `interface` syntax of §9 is still a sketch; it is settled with IPC v3.
