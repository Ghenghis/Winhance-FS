# HermesProof and Winhance-FS

[HermesProof](https://github.com/Ghenghis/HermesProof) (MIT) coordinates coding agents inside **one** project: tasks, file locks,
handoffs, an evidence ledger and release gates. Winhance-FS looks at the **whole PC**: every drive, project and assistant, and the
person who decides. This page says what Winhance-FS takes from HermesProof, what it does better from where it stands, and what it leaves
alone. Based on the released HermesProof v0.9.0, and checked beside it (`tests/e2e/hermesproof_live.py`).

**The rule:** HermesProof stays the only owner of tasks, locks and approvals of agents. Winhance-FS reads its folder and never writes there,
gives no locks, and is no second coordinator. Two coordinators for one project would be worse than none.

## What is used

| From HermesProof | In Winhance-FS | Why it helps |
|---|---|---|
| Tasks, locks, presence, handoffs, tickets | **Agents page** and `work_board`: all pinned projects at once | HermesProof shows one workspace at a time; a person with ten projects sees none of the others |
| Watchdog, stale locks and claims | **Findings and quiet notices** while the app runs: an agent went silent with locks, a lock ran out, a task waits for something finished, a request without an answer | Nobody has to ask; each finding is told once and can be turned off on the Automatic page |
| One workspace root | **Split coordination found**: two checkouts of one project that each have a coordination folder | The agents do not see each other's locks, and neither HermesProof notices |
| Evidence ledger (hash chain) | The chain is verified and shown; receipts of Winhance-FS name what each result depended on (`evidence_lookup`) | A test is not run again while nothing it depends on changed |
| Locks | An approved repair **waits** while another agent holds a lock on what it would change | An assistant's file is not changed under its hands, by anyone |
| Handoff packets | `agent_handoff` and the Evidence page: a redacted file for another PC, with open tasks | Works without a shared server, holds no paths, names or keys |
| Client installer and health | **Assistants page**: which assistants are connected, what is broken, connect or repair with one press and undo | A moved or updated server stops working without a word; editing JSON by hand breaks files |
| Prompts and playbooks | **MCP prompts**: start work, before running checks, file will not save, move a project, free space, check a game build, hand over | An assistant uses the tools in the right order without being taught |
| Truth gates | `scripts/release_gates.py` and the release build: pinned actions, one version, no keys, no private folders, every file compared with its checksum, `SHA256SUMS.txt`, a list of parts (SBOM), build attestation, tool descriptions with nothing hidden, the old tools still answering | A release says what it is made of and where it was built, and anyone can check it |

## What is left alone, and why

| HermesProof has | Not in Winhance-FS because |
|---|---|
| Claiming tasks, giving and taking locks, sending messages | It owns them. `work_board` tells an assistant to do it there |
| Ranking models and providers, benchmarks (HP-MHA) | It says nothing about drives, files or projects |
| Serena (symbols, references, refactoring) | A code tool; HermesProof ships and governs it |
| Capability packs, running helper programs, scheduled runners | Winhance-FS has no way for an assistant to start a program, and gets none |
| GitLab and merge-request tools | Accounts and remote repositories stay with the tools that have them |
| Its updater | Winhance-FS has its own installer and winget manifest |

Use both together: connect HermesProof and Winhance-FS to the same assistants (Assistants page), pin the projects in Winhance-FS, and let
HermesProof keep the locks.
