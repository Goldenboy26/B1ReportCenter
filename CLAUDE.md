# CLAUDE.md - SAP B1 Print Guard (reprint approval + export approval)

**The single documentation file for the whole application.** Read it first. Write for a reader with no chat history: facts and file paths, no "as discussed earlier".

**Rules for every session (LLM or human):**
1. At the end of EVERY session append an entry to section 12 (asked / done / files / decisions / open / next) and refresh section 5 (status).
2. Say "not compiled / not run" until the user reports a real build or test. The authoring sandbox has no Windows, SAP SDK, SQL Server or C# compiler.
3. Deliver only the files that changed. Keep one file per concern; do not create new README/notes files, extend this one.
4. Never guess DLL paths, menu IDs, event members, column meanings or layout codes. Ask for probe output (section 4).
5. Keep it simple. Session 7 threw away a large design because it solved problems the user does not have. Before adding a component, check it against section 1.

---

## 1. Goal (what the user actually wants)
Two controls inside SAP Business One 10.0 (SQL Server), nothing more:
1. **Reprint approval.** When a user prints a B1 document that was **already printed once**, B1 must not print until an **authorizer** types his password. Every reprint is logged with the authorizer's name.
2. **Export approval.** Users may not export a layout (PDF, DOCX, XLSX, CSV, TXT, and so on) unless an **authorizer** types his password for that one export.

Not goals: server-side rendering, previews, a broker, report lists, print queues, per-user passwords for ordinary users.

## 2. Decisions (settled with the user unless marked otherwise)
| # | Decision |
|---|---|
| D1 | Small **Guard add-on inside B1** (UI API, x86). The broker/Crystal/viewer work is archived (section 6). |
| D2 | **Probe first** (section 4): menu IDs, event members and what can be cancelled are never guessed. |
| D3 | Only **authorizers** have passwords. Ordinary users are identified by their B1 login. |
| D4 | An authorizer types his own password on the same screen, one approval per action. An authorizer cannot approve himself. |
| D5 | Authorizers are a list kept by the administrator. Any B1 user (superuser or not) can be added. Any authorizer may approve any other user. |
| D6 | Administrators are a separate named list. They set, reset and disable authorizer passwords. No password expiry. After 5 wrong attempts the authorizer is locked until reset. |
| D7 | Monitored layouts in a parameter table. **Cannot work as written** (R5): see D19. |
| D8 | Print Preview is checked like Print, but a print is counted only when it is actually let through. No reprint limit. |
| D9 | Treating B1's own Printed flag as "already printed" only if a test confirms a real print sets it. **Still open**; history currently starts empty. |
| D10 | **Changed in session 11:** no per-user export right. Every export needs approval. |
| D11 | An approval is bound to (user, document, action) and used once. |
| D12 | Approval is on the same screen. Remote approval is a possible later phase. |
| D13 | Layout export and PDF/e-mail from the document form are mandatory. Grid export, Query Manager and PDF printers are covered only if a cancellable event exists. |
| D14 | If the check cannot run for a monitored document, block with a clear message (fail closed). |
| D15 | Storage is user-defined tables (UDTs) in each company database. **Limit: anyone with database access can read or alter them.** |
| D16 | Real control needs B1 authorizations (native Print/Export rights) and the add-on starting for every user. |
| D17 | Read-only log list form, not a priority. |
| D18 | SQL Server, B1 10.0, Visual Studio 2019, SDK in `C:\Program Files (x86)\SAP\SAP Business One SDK`, add-on x86. |
| D19 | **Assumed, not confirmed by the user:** "already printed" is per (document type, DocEntry), whatever the layout. Types covered now: A/R Invoice (form 133), Delivery (form 140). |

## 3. Design and current implementation (`Guard/`)
| File | Content |
|---|---|
| `Guard.csproj` | net48, x86, references `SAPBusinessOneSDK.dll` |
| `Program.cs` | B1 connection; menu **Modules > Print Guard** (Set up tables, Authorizers, Test approval dialog); routes menu and print events |
| `Store.cs` | table setup, admin check, authorizer passwords (PBKDF2-SHA256, 210000 iterations), approval log, print counts |
| `Forms.cs` | authorizer form (set/reset, disable, make admin) and approval dialog |
| `ReprintGuard.cs` | cancels preview/print of an already printed document, opens the dialog, re-invokes the menu command |
| `ExportGuard.cs` | cancels export/send commands, opens the dialog, re-invokes the menu command |

**UDTs:**
| UDT | Content |
|---|---|
| `@RG_AUTH` | Code = authorizer user code; Hash, Salt, Iter, Status (Active/Locked/Disabled), Fails |
| `@RG_ADMIN` | Code = administrator user code |
| `@RG_PRINT` | Code = objType\|DocEntry; DocNum, Count, LastUser, LastAt |
| `@RG_APPROVAL` | one row per attempt: Action, User, Auth, Doc, Result, At, UsedAt (UsedAt is not written yet) |
| `@RG_CONFIG` | MaxFailed (5), ApprovalMinutes (10, not used yet) |

`@RG_USEREXP` was removed in session 11 and `@RG_LAYOUT` was never created.

**Print flow:** menu 519/520/521/522 on a covered document: count 0 lets it through; otherwise cancel, ask for approval, re-invoke once (10-second window). A print is counted on the successful PrintEvent after 520/522. Print from the viewer window (type 10004100) is attributed to the last previewed document and counted when let through.

**Setup:** run by a B1 superuser; the first one to run it becomes the first administrator. Tables are created in the company currently logged into.

**Export flow:** menu 7176, 7172, 7174, 7173, 7175, 7169, 7170, 3337, 6657, 6659, 6660 on form 133 or 140 is always cancelled, approval is asked (action `EXPORT`), and the command is re-invoked once (10-second window, same command and same document). A document with no DocEntry (not yet added) is blocked. In the viewer window (10004100) approval is asked even if no document is known (`viewer|unknown`). For 10 seconds after a blocked export the PrintEvent is cancelled too (R4: Text), until another menu command is used. Other forms are not guarded.

## 4. Probe (`GuardProbe/`) and results
Read-only add-on; log in `%TEMP%\GuardProbe.log`; menu **Modules > Guard Probe**. Run on production GLRI_PROD1 (B1 version 1000230, patch name not sent).

- **R1** PrintEvent has BeforeAction and ActionSuccess. MenuEvent has no success flag. PrintEventType is always preview, so classify by the last menu uid.
- **R2** Form 133 = A/R Invoice, 140 = Delivery. `DBDataSources.Item(0)` gives DocEntry and DocNum (empty on a blank form).
- **R3** `Printed` (Y/N) exists on the document header tables. Whether a real print sets it is not tested.
- **R4** Document form uids: 518 Page Setup, 519 Preview, 520 Print, 521 Preview Layouts, 522 Select Layout and Print; Send 3337/6657/6660/6659; Export 7176 PDF, 7172 Text, 7174 Unformatted, 7173 Image, 7175 XML, 7169 Excel, 7170 Word. Cancelling worked on 520, 521, 522, 3337, 7176, and 7172 (via PrintEvent). 7169/7170/7175 were not cancel-tested.
- **R5** The layout cannot be known at cancel time.
- **R6** Viewer window (type 10004100): Print is menu 520 only, with no document data.
- **R7** Not tested: re-invoke after cancel, Printed flag on a real print, viewer export/send, bulk Document Printing, grid export, Query Manager export, Auto Export PDF (menu 47628). No test company.

## 5. Status (end of session 13)
**No Guard code has been confirmed compiled or working.** The user reported the runtime error `Invalid object name '@RG_ADMIN'` (table missing); `Store.cs` now shows a clear message for that. No report yet that setup succeeded.

| Item | State |
|---|---|
| Table setup, authorizer form, approval dialog | Written, not verified |
| Reprint guard (invoice, delivery) | Written, not verified |
| Export guard (invoice, delivery) | Written, not verified |
| Approver list and remove-admin button | Offered, not decided |
| Read-only log form, B1 authorization guide, auto-start, tests | Not started |
| Archive of the old broker work (section 6) | User action, not confirmed |

## 6. Archive of the previous design (sessions 1-6)
`Broker/`, `Reports/`, `Docs/*.sql` are not part of the product. Keep them in a git branch:
```
git checkout -b archive/broker-b3
git add -A && git commit -m "Archive broker + report center design (sessions 1-6)"
git push origin archive/broker-b3
git checkout main        # then delete Broker/, Reports/, Docs/*.sql from main
```
Lessons: user-chosen passwords are only as strong as the user picks them; the add-on cannot fail closed if it is not running; "already printed by exact parameters" does not work for free-parameter reports, but by document does.

## 7. Next steps in order
| # | Step | Who |
|---|---|---|
| 1 | Build `Guard` (x86), run Set up tables, preferably on a test company; send errors | user |
| 2 | Test: first print free; second print asks approval; approval prints once; count rises; repeat as a normal user. Test each export and send command: blocked, then works once after approval | user |
| 3 | Confirm D19; decide on the approver list options | user |
| 4 | Fix what the tests show | Claude |
| 5 | Log list form | Claude |
| 6 | B1 authorization guide, auto-start, limits text for management | Claude + administrator |
| 7 | Pilot on one company; review logs for gaps | user |

**Approver options offered:** (a) current rule plus approver list and remove-admin button (recommended); (b) each approver limited to certain users; (c) approvers can appoint approvers.

## 8. Limits that must be stated honestly
- If the add-on is not running, B1 prints and exports normally and nothing is logged.
- Anyone with database access can read or alter the guard tables and history.
- Only invoice and delivery forms have guarded exports. Reports, grids, Query Manager, PDF printers and Auto Export PDF (menu 47628) are not guarded.
- Cancel was tested by the probe only for 3337, 7176 and 7172; the other export/send commands are untested.
- Viewer printing may check the wrong document when several previews are open, and counts even if the print is then cancelled.
- Bulk Document Printing and other untested routes may bypass the guard.
- Screenshots cannot be prevented.
- An authorizer's password is set by the administrator, who therefore knows it.

## 9. Repository map
| Path | Purpose |
|---|---|
| `CLAUDE.md` | this file |
| `Guard/` | the add-on (section 3) |
| `GuardProbe/` (`Probe/`) | diagnostic probe |
| branch `archive/broker-b3` | sessions 1-6 |

## 10. Verify list for the user
B1 patch level; B1 client is 32-bit; a test company; who may register add-ons; document types in scope beyond invoice and delivery.

## 11. Decision log
- s1-s5 (2026-12-14..15): hybrid broker design (archived).
- s6 (2026-12-16): review, 27 findings; user questioned the complexity.
- s7: direction changed to the Guard add-on (D1-D18).
- s8-s9: probe results; D19 proposed.
- s10-s12: Guard written; D10 changed; D19 assumed.

## 12. Session log (append newest last)
### Sessions 1-6 (archived design)
Thin add-on plus broker (report list, viewer, server-side render, print gate, report passwords, audit). Never compiled by the user.

### Session 7 - 2026-12-16 - simplification
User described the need as passwords that bypass the reprint block, plus no unauthorized export. Design rewritten; `GuardProbe` written.

### Sessions 8-9 - 2026-12-16 - probe runs
Results R1-R7 (section 4). Fixed field reflection in `Probe.cs`. D19 proposed.

### Session 10 - Guard foundation
Added `Guard/`: table setup, admin bootstrap, authorizer form, approval dialog with lockout and log. User then hit `Invalid object name '@RG_ADMIN'`; added a clear missing-table message. User asked about adjusting approvers; options offered (section 7).

### Session 11 - reprint guard
Asked: remove `RG_AUTH` and `RG_USEREXP`, proceed. Done: removed `@RG_USEREXP`; kept `@RG_AUTH` because it holds the password hashes; added `ReprintGuard.cs`; updated `Store.cs`, `Program.cs`. Not compiled or run.

### Session 12 - documentation
Asked: add everything to `CLAUDE.md`. Done: rewrote this file with the current state. No code changed.
Open: build and test results, D19, D9, approver options, `@RG_AUTH` removal if still wanted. Next: section 7.

### Session 13 - export guard
Asked: proceed to the next task. Done: added `Guard/ExportGuard.cs`; wired it in `Program.cs`; in `ReprintGuard.cs` an approval now applies only to the same document (D11; before, it was tied to the menu command only). Decisions (Claude, to be confirmed): exports guarded on invoice and delivery only; unadded documents blocked from export. Not compiled against the SAP SDK and not run; only a syntax and type check against hand-written stand-in SAP types passed.
Open: build and test results, D19, D9, approver options. Next: section 7, steps 1-3.