# CLAUDE.md - SAP B1 Print Guard (reprint approval + export approval)

**The single documentation file for the whole application.** Read it first. Write for a reader with no chat history: facts and file paths, no "as discussed earlier".

**Rules for every session (LLM or human):**
1. At the end of EVERY session append an entry to section 12 (asked / done / files / decisions / open / next) and refresh section 5 (status).
2. Say "not compiled / not run" until the user reports a real build or test. Nothing in this repository has ever been compiled by the user (the authoring sandbox has no Windows, SAP SDK, SQL Server or C# compiler).
3. Deliver only the files that changed. Keep one file per concern; do not create new README/notes files, extend this one.
4. Never guess DLL paths, menu IDs, event members, column meanings or layout codes. Ask for probe output (section 4).
5. Keep it simple. Session 7 threw away a large design because it solved problems the user does not have. Before adding a component, check it against section 1.

---

## 1. Goal (what the user actually wants)
Two controls inside SAP Business One 10.0 (SQL Server), nothing more:
1. **Reprint approval.** When a user prints a B1 document (for example an A/R Invoice, identified by document number / DocEntry) on a **monitored layout** and that document was **already printed once on that layout**, B1 must not print until an **authorizer** types his password. Every reprint is logged with the authorizer's name.
2. **Export approval.** Users may not export the layout (PDF, DOCX, XLSX, CSV, TXT, and so on) unless they have the export right. If they do not, an **authorizer** must type his password for that one export.

Not goals: server-side rendering, previews, a broker, report lists, print queues, per-user passwords for ordinary users.

## 2. Decisions (settled with the user in session 7; do not re-litigate without a reason)
| # | Decision |
|---|---|
| D1 | Direction: small **Guard add-on inside B1** (UI API, x86). The broker/Crystal/viewer/print-gate work is archived (see 6). |
| D2 | **Probe first** (section 4): menu IDs, event members and what can be cancelled are never guessed. |
| D3 | Only **authorizers** have passwords. Ordinary users are identified by their B1 login (user code read from the B1 connection). |
| D4 | Reprint and export are approved by an **authorizer typing his own password** on the same screen, one approval per action. An authorizer cannot approve himself. |
| D5 | **Authorizers** are a fixed list kept by the administrator. Any authorizer may approve any user (pilot). |
| D6 | **Administrators** are a separate named list (1-2 people), not "all B1 superusers". Authorizer passwords are **set and reset by the administrator** (add-on form, because B1 cannot hash). No password expiry. After 5 wrong attempts the authorizer is **locked until the administrator resets**. |
| D7 | "Monitored layouts" are a **parameter table** set by the administrator: layout code + flag "reprint needs approval" + flag "export needs approval". Only monitored layouts are checked; everything else works normally. |
| D8 | "Already printed" is **per (company, object type, DocEntry, layout)**. The add-on keeps its **own print table** with a counter. Print Preview is checked like Print, but a print is **counted only when it is actually let through**. No reprint limit; every reprint is logged. |
| D9 | If the document is already marked as printed by B1 itself (its own printed flag) and our table has no row, treat it as already printed **if the probe confirms that flag on the user's document types**; otherwise start clean at go-live. |
| D10 | Export right is **per user** (one flag). Rule: on a monitored layout a user without the export right needs an authorizer's approval for each export. |
| D11 | An approval is bound to (user, document, layout, action), valid **10 minutes (configurable)**, **consumed on first successful use**. |
| D12 | Approval is **on the same screen** (authorizer comes to the desk and types). Remote approval (request/approve later) is a possible later phase, not now. |
| D13 | Export scope: layout export from the viewer (a) and PDF/e-mail from the document form (d) are mandatory. Grid "Export to Excel", Query Manager results and printing to a "PDF printer" are only covered if the probe finds a cancellable event; otherwise they are stated as limits and handled by B1 authorizations. |
| D14 | If the check cannot run for a monitored layout (UDT missing, DB error, add-on error): **block with a clear message** (fail closed). Non-monitored layouts are untouched. |
| D15 | Storage: **user-defined tables (UDTs)** created through the DI API, in each company database, one company for the pilot, data per company. B1 authorizations restrict the tables to administrators. **State the limit: anyone with database access can read or alter these tables.** |
| D16 | Real control needs **B1 authorizations**: native Print/Export rights removed for ordinary users so printing is only possible through the add-on's route, and the add-on registered to start for every user. This is an administrative decision, not code. |
| D17 | A read-only **log list form** in the add-on (print table, approval log). Not a priority for the first release. |
| D18 | Environment: SQL Server, B1 10.0, Visual Studio 2019, SDK in `C:\Program Files (x86)\SAP\SAP Business One SDK`. Add-on is x86 (confirm the B1 client process is 32-bit). |

## 3. Design (target, not yet built)
**Guard add-on** subscribes to the UI API print/layout/menu events, decides, and cancels (`BubbleEvent=false`) the ones that need approval. After a valid approval it lets the same action through (re-invoke of the menu command inside a short allow-window). **Exactly how depends on the probe results.**

**UDTs (prefix `RG_`; names are proposals):**
| UDT | Content |
|---|---|
| `@RG_LAYOUT` | Code = layout code; `U_ReprintAppr` Y/N, `U_ExportAppr` Y/N, `U_Active` |
| `@RG_AUTH` | Code = authorizer user code; hash (base64), salt, iterations, `U_Status` Active/Locked/Disabled, `U_Fails` |
| `@RG_ADMIN` | Code = administrator user code |
| `@RG_USEREXP` | Code = user code; `U_CanExport` Y/N |
| `@RG_PRINT` | Code = objType\|DocEntry\|layout; DocNum, count, last user, last date/time |
| `@RG_APPROVAL` | one row per approval attempt: action (REPRINT/EXPORT), user, authorizer, document, layout, result, requested/consumed time |
| `@RG_CONFIG` | `ApprovalMinutes` (10), `MaxFailed` (5), ... |

**Flows**
- *Print / Print Preview of a monitored layout:* identify document + layout -> look up `@RG_PRINT` (and B1's printed flag if D9 applies) -> never printed: let through and count -> already printed: cancel, show approval dialog (authorizer user code + password) -> valid: write `@RG_APPROVAL`, let the action through once, increment the counter -> invalid: log, count the failure, stay cancelled.
- *Export of a monitored layout:* user has export right -> let through (log). Otherwise same dialog, action EXPORT.
- *Admin forms:* authorizer password set/reset (hash with the existing PBKDF2 code), lock/unlock, read-only log list.

**Reuse from the archived work:** `Crypto.cs` `PasswordHasher` (PBKDF2-SHA256, constant-time compare), `CredentialService.PolicyError` and its tests, the lockout idea. The SQL stored-procedure/RSM schema is **not** reused (UDTs instead).

## 4. Probe (`GuardProbe/`, delivered in session 7, not compiled)
Read-only add-on that answers: which events/menu commands fire for Print, Print Preview, PDF/e-mail, layout export; whether document, layout code and B1's printed flag are readable at that moment; whether the action can be cancelled; whether it can be re-invoked after a cancel.
Files: `GuardProbe.csproj`, `Program.cs`, `Probe.cs`, `App.config`. Log: `%TEMP%\GuardProbe.log`. Menu: **Modules > Guard Probe** (dump menus, dump "printed" columns, toggle cancel of print/layout events, toggle cancel of matching menu commands, re-invoke last cancelled command).

**Scenarios to run (note the exact steps next to the log):**
1. Start the probe. Run "Dump all menus" and "Dump 'printed' columns".
2. Open a **posted** A/R Invoice (and one other type, for example Delivery). Use: toolbar Print, toolbar Print Preview, File menu Print / Print Preview, right-click, and any Send/Export/PDF/e-mail command.
3. In the **preview window**, press every export/save/print button.
4. B1 **Document Printing** (bulk) utility, and printing the same document through it.
5. Grid "Export to Excel" on a list, and a Query Manager result export.
6. Switch ON "cancel print/layout events" and repeat 2-4: does each action really stop?
7. Switch ON "cancel matching menu commands" and repeat: which commands stop? Then run "Re-invoke last cancelled menu command": does the action go through?
8. Print the same invoice twice and compare the logged printed-flag value before and after.
Send: the log file, the exact B1 version/patch, and a note of which actions did NOT stop.

**What the results decide:** which event is the hook for print vs export; where the layout code and DocEntry come from; whether "count only when let through" is possible (an after-action event); whether the preview-window export can be intercepted at all (if not, it must be blocked by B1 authorizations, and that becomes a stated limit).

## 5. Status (as of 2026-12-16, end of session 7)
**Nothing compiled or run by the user.**
| Item | State |
|---|---|
| Probe add-on | Written (session 7). Event names and handler signatures are from memory: VERIFY at first build. |
| Guard add-on (approval dialogs, UDT setup, admin forms, log form) | **Not started** (waits for the probe). |
| UDT creation script/code | Not started. |
| B1 authorization setup guide (remove native Print/Export for users, auto-start the add-on) | Not started. |
| Archive of the old broker/add-on work | **Not done yet**: user action (see 6). |

**Not implemented (everything in the target design):** layout/authorizer/admin/export-right/print/approval UDTs; approval dialog; reprint check; export check; admin forms (authorizer password set/reset, unlock); read-only log form; fail-closed behaviour; B1 authorization guide; installation/auto-start; tests.

**Verify at first build:** `SAPBusinessOneSDK.dll` provides `SAPbouiCOM` and `SAPbobsCOM` types (else send `dir` of the SDK `Lib` folder); `Application.PrintEvent`, `Application.LayoutKeyEvent` and their info types; `mt_POPUP` menu parent under Modules (id 43520); `Application.ActivateMenuItem` re-invoke inside a menu handler; `Form.DataSources.DBDataSources.Item(0)` as header table; B1 client process bitness (x86).

## 6. Archive of the previous design (session 1-5)
The broker (`Broker/`), report list/viewer add-on (`Reports/`), `Docs/01-03` SQL, the old CLAUDE.md and the review findings of session 6 are **no longer part of the product**. Keep them in a git branch, not in the working tree:
```
git checkout -b archive/broker-b3
git add -A && git commit -m "Archive broker + report center design (sessions 1-6)"
git push origin archive/broker-b3
git checkout main        # then delete Broker/, Reports/, Docs/*.sql from main and add GuardProbe/
```
Lessons worth keeping from the archive: user-chosen passwords are only as strong as the user picks them; the add-on cannot be fail-closed if it is not running (D16); "already printed by exact parameters" does not work for free-parameter reports, but "by DocEntry + layout" does for documents; Docnet/PDFium and Crystal x64 licensing were never verified.

## 7. Next steps in order
| # | Step | Who | Output |
|---|---|---|---|
| 0 | Archive the old work (section 6); put `GuardProbe/` in the repo | user | clean tree |
| 1 | Build `GuardProbe` (VS 2019, x86); send compiler errors, or `dir` of SDK `Lib` if types are missing | user | compiling probe |
| 2 | Run the probe scenarios (section 4) on a **test company**; send log + B1 version/patch | user | probe data |
| 3 | Fix the design from the probe (hook events, document/layout identification, export limits); update sections 2-3 | Claude | updated design |
| 4 | Create UDTs (DI API setup code) and the config/admin seed; authorizer password form; admin list | Claude | `Guard/` project, UDT setup |
| 5 | Reprint guard (print table, approval dialog, allow-once, counter, log) | Claude | working reprint control |
| 6 | Export guard (export right, per-action approval) | Claude | working export control |
| 7 | Read-only log list form | Claude | log form |
| 8 | B1 authorization guide + add-on auto-start + limits text for management | Claude + administrator | deployment checklist |
| 9 | Pilot on one company; review the logs for gaps (prints outside the add-on) | user | go / no-go |

## 8. Limits that must be stated honestly
- If the add-on is not running (closed, crashed, not installed on a PC), B1 prints and exports normally and nothing is logged. Mitigation: auto-start, native Print/Export rights removed (D16), review the print log for gaps.
- Anyone with database access (SQL, Query Manager with rights, DI API) can read or alter the guard tables and the print history.
- Export paths the probe finds not cancellable (for example from the preview window, grids, Query Manager) and printing to a PDF printer can only be reduced through B1 authorizations and workstation settings.
- Screenshots and transcription cannot be prevented.
- An authorizer's password is as strong as the administrator sets it; the administrator knows it when assigning.
- "Count only when let through" depends on an after-action event the probe must confirm.

## 9. Repository map
| Path | Purpose |
|---|---|
| `CLAUDE.md` | this file |
| `GuardProbe/` | session 7 probe add-on (`GuardProbe.csproj`, `Program.cs`, `Probe.cs`, `App.config`); delete or keep as a diagnostic tool once the Guard exists |
| `Guard/` (future) | the real add-on |
| branch `archive/broker-b3` | everything from sessions 1-6 |

## 10. Verify list for the user
B1 patch level (for example 10.0 FP 2405); B1 client is 32-bit; the test company is not production; who may register add-ons; the exact B1 document types in scope (A/R Invoice, Delivery, Credit Memo, Incoming Payment, ...).

## 11. Decision log
- 2026-12-14..15 (s1-s5): hybrid broker design, report password flow (now archived).
- 2026-12-16 (s6): review of the broker design; 27 findings; user questioned the complexity.
- 2026-12-16 (s7): **direction changed** to a small Guard add-on (D1-D18); probe written; CLAUDE.md rewritten; broker work archived by decision.

## 12. Session log (append newest last)
### Sessions 1-6 (archived design)
Built the thin add-on + broker architecture (report list, viewer, server-side Crystal render, print/reprint gate, user-chosen report passwords, hash-chained audit) and reviewed it in session 6 (findings F-01..F-27, now only in branch `archive/broker-b3`). Never compiled by the user.

### Session 7 - 2026-12-16 - simplification
Asked: the user said the whole thing is simply "a bunch of passwords per user that bypass the reprint prompt when a document number was already printed in the database, plus no unauthorized layout export in any format", and asked to revise what was done because it is too complex. A grilling interview (3 rounds) settled D1-D18.
Done: rewrote this file around the Guard design; wrote the `GuardProbe` add-on (4 files). No old code was changed or deleted (archive is a user action).
Files: `CLAUDE.md`, `GuardProbe/GuardProbe.csproj`, `GuardProbe/Program.cs`, `GuardProbe/Probe.cs`, `GuardProbe/App.config`.
Not compiled or run.
Open: probe results (section 4); whether B1 marks printed documents with its own flag on the user's document types (D9); exact document types in scope; whether preview-window export is interceptable.
Next: user builds and runs the probe and sends the log; then step 3 of section 7.

### Probe results (sessions 8-9, all run on production GLRI_PROD1; B1 version 1000230, patch name not yet sent)
R1 Events: PrintEvent has BeforeAction + ActionSuccess (after-event exists). MenuEvent has no success flag.
   Every PrintEvent reports PrintEventType=pet_PrintPreview, even for Export > Text, so classify by the last MenuEvent uid.
R2 Document: form type 133 = A/R Invoice, 140 = Delivery. DBDataSources.Item(0) gives DocEntry and DocNum
   (both empty on a blank form: treat as "no document").
R3 B1 printed flag: Printed (char Y/N) exists on ODLN ODPI OINV OJDT OPCH OPDN OPOR OQUT ORCT ORDR ORIN ORPD OVPM.
   Y on old documents, N on new ones (OINV 84129). Whether a real print sets it is NOT yet tested (D9 stays open).
R4 Menu hook uids on the document form: 518 Page Setup, 519 Preview, 520 Print, 521 Preview Layouts, 522 Select Layout and Print,
   Send 3337 Message / 6657 Mailer / 6660 Outlook / 6659 Fax, Export 7176 PDF / 7172 Text / 7174 Unformatted / 7173 Image /
   7175 Form to XML / 7169 MS-Excel / 7170 MS-Word. Cancelled with BubbleEvent=false (no after-event followed): 520, 521, 522, 3337, 7176.
   Export 7169/7170/7175 raise only MenuEvent and were not cancelled (regex did not match). 7172 also raised a PrintEvent (cancelled).
   Toolbar Preview = menu 519 (menu event, then PrintEvent), document readable.
R5 Layout: PrintEvent.ReportCode/ReportTemplate are always empty; LayoutKeyEvent never fired. Default layout opens without a dialog;
   its name appears only in the viewer window title (form type 10004100), after the action. Preview Layouts opens a picker (type 10060213),
   but its contents were never captured. RDOC name-to-code mapping is unreliable (viewer titles did not match the DocName rows found).
   => the layout cannot be known at cancel time on the document form.
R6 Viewer window (type 10004100): Print = MenuEvent 520 only (no PrintEvent, no success flag), and it has no document header datasource.
R7 NOT tested: re-invoke after cancel, whether a real Print changes Printed, viewer File>Export/Send, bulk Document Printing,
   grid Export to Excel, Query Manager export, the Auto Export PDF Configuration (menu 47628) route. No test company exists yet.
Consequence: monitor by document type + DocEntry (proposal D19), hook MenuEvent before-actions on document forms. D7 (layout flags) cannot work as written.

### Session 8-9 - 2026-12-16 - probe runs
Asked: user ran the probe five times (user-defined reports, menu dump, documents, RDOC query, cancel toggles) and asked to proceed.
Done: fixed field-reflection in Probe.cs (public fields); found one PrintEvent with before/after; mapped document
  menus, export/send uids and the printed-flag columns; showed menu-level cancel works. Results are in section 4 (R1-R7).
Files: Probe/Probe.cs (field reflection; OnItem/DumpForm and a COMMAND log line were proposed, not confirmed applied).
Decisions: D19 proposed, not confirmed.
Open: D19; re-invoke; flag change on real print; viewer export/send; bulk Document Printing; grid export; test company; B1 patch.
Next: UDT creation, authorizer password form, approval dialog (do not depend on the hook), then the reprint guard.
