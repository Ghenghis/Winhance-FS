# Process and service knowledge base (plan G1, G2)

Memory Cleaner says, for each process and Windows service, what it is, who makes it, whether ending or stopping it
is safe, what stops working and how to undo it. The answers come from two files shipped inside the app:

| File | Rows | Columns |
|------|------|---------|
| `src/Winhance.Infrastructure/Features/AdvancedTools/Knowledge/processes.json` | 327 processes | file name, publisher, verdict, what it is, what ending it does |
| `src/Winhance.Infrastructure/Features/AdvancedTools/Knowledge/services.json` | 317 services | name, verdict, what it is, what stops working |

## Verdicts

| Verdict | Shown as | Meaning |
|---------|----------|---------|
| `yes` | Safe to end / Safe to stop (green) | Nothing is lost and it starts again when needed |
| `caution` | Ask first (amber) | Open work or a feature is lost until it starts again |
| `no` | Windows needs it (red) | Windows, sign-in, the network or its protection needs it |
| (not listed) | Unknown (grey) | Not in the knowledge base. The app shows the description Windows or the program file gives and never says "safe" |

The guard lists Memory Cleaner enforces (`MemoryCleanerService.CoreSystemProcesses` and `EssentialServices`) always
win: a file can never mark one of them safe. Undo text follows from the verdict (start the program or service again,
or restart the PC; unsaved work cannot be brought back).

## Coverage

- **Services:** every Windows service on a Windows 11 23H2 PC (265 found by the service's program being in the
  Windows folder), plus services new in 24H2, Microsoft Defender's services and common third-party services (graphics,
  audio, browsers' updaters, game launchers, sync and remote-access tools). Per-user services such as
  `CDPUserSvc_4a1b2` are matched without their suffix. The test `Every_Windows_Service_On_This_PC_Is_Described` checks
  the PC it runs on.
- **Processes:** the parts of Windows a user sees in Task Manager, Office, browsers, chat and meeting apps, game
  launchers and anti-cheat, graphics and audio drivers' helpers, peripheral software (Logitech, Razer, Corsair,
  SteelSeries, MSI, ASUS), sync clients, developer tools, VPN and remote-access tools, and common antivirus products.

## Sources (G1)

The entries were written for this project from these public sources. No text is copied from them; each entry is a
short summary in our own words.

| Source | What it gave | Licence |
|--------|-------------|---------|
| Windows itself: the service's description and display name (Service Control Manager) and the program file's description and company (version resource) | What a service or program is; the fallback for anything not in the files | Read at run time from the PC |
| Microsoft Learn: "Guidance on disabling system services on Windows Server with Desktop Experience" and the per-service documentation | Which services are needed, which are safe to stop, and what breaks | Microsoft documentation, summarized |
| Chris Titus Tech WinUtil (`config/tweaks.json`, service presets) | Which services are commonly set to manual | MIT |
| Sophia Script for Windows (service functions) | Which services are optional on Windows 11 | MIT |
| Black Viper's service configurations (Windows 10 lists) | Cross-check of which services are optional | Public web pages, used as a cross-check only |
| Each publisher's own documentation of its helper processes | What third-party processes do | Summarized |

No authoritative database of memory leaks exists. Leaks are measured on this PC instead (plan G3 and G4: memory
history and leak detection).

## Updating it without a new release

A newer file placed in `%LocalAppData%\Winhance\Knowledge\processes.json` or `services.json` with a higher `version`
adds rows and replaces rows with the same name. A damaged file is ignored and the shipped knowledge stays. The app
never downloads it by itself (owner rule G0: background work is silent and sends nothing).
