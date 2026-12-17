# SPDX-License-Identifier: MIT
# SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
# os/locale/settings/en.ftl - Settings' English (roadmap 2.8c5a).

settings-name = Settings
settings-pages = Pages
settings-appearance = Appearance
settings-appearance-line = How everything on the screen looks: its size, light or dark, contrast and accent.
settings-appearance-scale = The size of text and everything else:
settings-appearance-100 = 100 %
settings-appearance-125 = 125 %
settings-appearance-150 = 150 %
settings-appearance-175 = 175 %
settings-appearance-200 = 200 %
settings-appearance-dark = Dark
settings-appearance-contrast = High contrast
settings-appearance-accent = The accent, on what is chosen and what has the focus (high contrast keeps its own):
settings-accent-blue = Blue
settings-accent-teal = Teal
settings-accent-green = Green
settings-accent-purple = Purple
settings-accent-pink = Pink
settings-accent-orange = Orange
settings-appearance-note = Every window changes at once, and the change is kept.
settings-revert = Revert
settings-defaults = Defaults
settings-display = Display
settings-display-line = The screen's mode: how many dots it shows, across and down.
settings-display-now = This screen, now:
settings-display-no-screen = No screen to draw on.
settings-display-unknown = The system did not say which modes there are.
settings-display-nowhere = This computer has nowhere to keep a choice, so it chooses the mode at every start.
settings-display-loader = From the next start, the computer chooses the mode itself.
settings-display-kept = From the next start: the mode chosen below.
settings-display-trial = From the next start: the mode chosen below, on trial. Keep it when it shows, or the start after it goes back.
settings-display-trying = This start is the trial of the mode chosen below. If you can read this, keep it; otherwise the next start goes back.
settings-display-not-kept = The mode tried at the last start was not kept, so this start went back.
settings-display-not-set = The mode chosen could not be set at the last start, so this start went back.
settings-display-refused = Not stored: only the system's own Settings may choose the mode.
settings-display-failed = Not stored: the choice could not be written.
settings-display-modes = The modes this screen offers:
settings-display-keep = Keep this mode
settings-display-default = Let the computer choose
settings-display-note = A mode chosen here shows from the next start, and is kept only if it is kept then.
settings-keyboard = Keyboard
settings-keyboard-line = What a key held down does.
settings-keyboard-repeat = A key held down types again
settings-keyboard-delay = How long it is held first:
settings-keyboard-delay-short = Short
settings-keyboard-delay-medium = Medium
settings-keyboard-delay-long = Long
settings-keyboard-delay-longest = Longest
settings-keyboard-rate = How fast it types then:
settings-keyboard-rate-slow = Slow
settings-keyboard-rate-medium = Medium
settings-keyboard-rate-fast = Fast
settings-keyboard-rate-fastest = Fastest
settings-keyboard-try = Hold a key down here to try it
settings-keyboard-layout = Layout:
settings-keys = The system's keys, each held with Super:
settings-keys-settings = Open Settings
settings-keys-minimise = Minimise the window
settings-keys-workspace = The next workspace
settings-keys-send = The window to the next workspace
settings-keys-motion = Reduce motion, on and off
settings-keys-pin = The window always on top
settings-keys-waiting = Press the keys
settings-keys-press = Hold Super and press the new keys for it. Esc keeps the old ones.
settings-keys-taken = Another of these has those keys already: nothing changed.
settings-keys-fixed = Those keys are the system's and stay where they are: nothing changed.
settings-keys-invalid = Hold Super with a letter, a number, a function key or punctuation: nothing changed.
settings-keys-refused = Only the system's own Settings may change these keys.
settings-keys-failed = The keys could not be kept: nothing changed.
settings-shortcuts = Shortcuts
settings-shortcuts-line = The keys each app's commands answer to.
settings-cmds-apps = Apps
settings-cmds-table = Their commands
settings-cmds-command = Command
settings-cmds-keys = Keys
settings-cmds-change = Change keys
settings-cmds-none = None
settings-cmds-press = Press the new keys for it. Esc keeps the old ones; Backspace leaves it none.
settings-cmds-pick = Choose a command first.
settings-cmds-taken = Another command of this app has those keys already: nothing changed.
settings-cmds-fixed = Those keys are the system's: nothing changed.
settings-cmds-invalid = Hold Ctrl or Alt with those keys, or use F1 to F12: nothing changed.
settings-cmds-failed = The keys could not be kept: nothing changed.
settings-cmds-later = An app takes its new keys the next time it starts.
settings-cmds-copy = Copy
settings-cmds-cut = Cut
settings-cmds-paste = Paste
settings-cmds-select-all = Select all
settings-cmds-undo = Undo
settings-cmds-redo = Redo
settings-pointer = Pointer
settings-pointer-line = How the pointer follows the mouse, and which hand its buttons are for.
settings-pointer-speed = How far the pointer goes, against how far the mouse does:
settings-pointer-50 = 50 %
settings-pointer-75 = 75 %
settings-pointer-100 = 100 %
settings-pointer-150 = 150 %
settings-pointer-200 = 200 %
settings-pointer-left = Left-handed: the right button is the main one
settings-input-note = Every program follows the change at once, and the change is kept.
settings-about = About
settings-about-line = This computer, its system, and the licences of the parts it is made of.
settings-security = Security
settings-security-line = The keys this computer trusts to sign its programs.
settings-copy = Copy
settings-security-platform = The system's own programs are signed with this key:
settings-security-unsigned = None. This is a development build, and its programs are not signed.
settings-security-publishers = Publishers whose programs this computer runs (/System/KeyVault):
settings-security-none = None.
settings-security-more = { $n ->
    [one] and one more key
   *[other] and { $n } more keys
 }
settings-security-note = Read-only for now: who may change these is decided with the system's users.
settings-about-cpus = { $n ->
    [one] One processor running
   *[other] { $n } processors running
 }
settings-about-memory = { $mib } MiB of memory
settings-about-free = { $mib } MiB free
settings-about-unknown = The system did not say what it is.
settings-about-copy-info = Copy system info
settings-about-licences = Parts made by others, each under its own licence (the full texts are in /System/Licenses):
settings-about-no-licences = The list of licences could not be read.
settings-about-more = { $n ->
    [one] and one more
   *[other] and { $n } more
 }
