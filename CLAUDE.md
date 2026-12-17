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
2. **Export approval.** Users may not export (PDF, DOCX, XLSX, CSV, TXT, e-mail/send, any platform) **anything** unless an **authorizer** types his password for that one export. *(Session 14 clarification by the user: this must also hold OUTSIDE the document forms, i.e. for reports and other modules. See section 5B.)*

Not goals: server-side rendering, previews, a broker, report lists, print queues.

**Two kinds of content (user terms, session 15; the user's message was ambiguous, this is Claude's reading, to be confirmed in Q-A, section 13):**
- **Layout content type** = a layout of a document, previewed/printed/exported from inside a document module (A/R Invoice, Delivery; form types 133/140). This is what the Guard handles today.
- **Report content type** = a report opened from the B1 main menu, not tied to any document module. Example given: Sales - A/R > Sales Reports > EDP > EDP Final Tr > 1. Final Tr Loading Tabulation. **Not handled today.**

**Priority (user, session 15): do report content type FIRST.**

## 2. Decisions (settled with the user unless marked otherwise)
| # | Decision |
|---|---|
| D1 | Small **Guard add-on inside B1** (UI API, x86). The broker/Crystal/viewer work is archived (section 6). |
| D2 | **Probe first** (section 4): menu IDs, event members and what can be cancelled are never guessed. |
| D3 | Only **authorizers** have passwords. Ordinary users are identified by their B1 login. |
| D4 | An authorizer types his own password on the same screen, one approval per action. An authorizer cannot approve himself. |
| D5 | Authorizers are a list kept by the administrator. Any B1 user (superuser or not) can be added. Any authorizer may approve any other user. |
| D6 | Administrators are a separate named list. They set, reset and disable authorizer passwords. No password expiry. After 5 wrong attempts the authorizer is locked until reset. |
| D7 | Monitored layouts in a parameter table. **Cannot work as written** (R5): the layout is unknown at cancel time. See D19 and section 5B (gap G4). |
| D8 | Print Preview is checked like Print, but a print is counted only when it is actually let through. No reprint limit. |
| D9 | Treating B1's own Printed flag as "already printed" only if a test confirms a real print sets it. **Still open**; history currently starts empty. |
| D10 | Changed in session 11: no per-user export right. Every export needs approval. |
| D11 | An approval is bound to (user, document, action) and used once. |
| D12 | Approval is on the same screen. Remote approval is a possible later phase. |
| D13 | Layout export and PDF/e-mail from the document form are mandatory. Grid export, Query Manager and PDF printers are covered only if a cancellable event exists. **Superseded in intent by session 14 (section 1 goal 2): they are now required; feasibility per channel is unknown until probed.** |
| D14 | If the check cannot run for a monitored document, block with a clear message (fail closed). |
| D15 | Storage is user-defined tables (UDTs) in each company database. **Limit: anyone with database access can read or alter them.** |
| D16 | Real control needs B1 authorizations (native Print/Export rights) and the add-on starting for every user. **See conflict C1 in section 5B: native rights and same-screen approval pull in opposite directions.** |
| D17 | Read-only log list form, not a priority. |
| D18 | SQL Server, B1 10.0, Visual Studio 2019, SDK in `C:\Program Files (x86)\SAP\SAP Business One SDK`, add-on x86. |
| D19 | **Assumed, not confirmed by the user:** "already printed" is per (document type, DocEntry), whatever the layout. Types covered now: A/R Invoice (form 133), Delivery (form 140). |
| D20 | **User decision, session 15: simplify to a password only.** Approval = the user's OWN predefined password, no authorizer. **Supersedes D3, D4, D5** (authorizer list; "cannot approve himself" no longer applies). D6 stays in spirit (administrator can reset; lock after 5 wrong attempts). How a user first sets and later changes the password is open (Q-B). **Honest effect:** the control becomes a personal confirmation plus a log, not a second pair of eyes. Anyone who knows a user's password, or who is allowed to set it, passes. |
| D21 | **User decision, session 15: order of work** = report content type (main-menu reports) first; then layout export fix; then other document types. |

## 3. Design and current implementation (`Guard/`)
| File | Content |
|---|---|
| `Guard.csproj` | net48, x86, references `SAPBusinessOneSDK.dll` |
| `Program.cs` | B1 connection; menu **Modules > Print Guard** (Set up tables, Authorizers, Test approval dialog); routes menu and print events: ExportGuard first, then ReprintGuard |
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

**Export flow:** menu 7176, 7172, 7174, 7173, 7175, 7169, 7170, 3337, 6657, 6659, 6660 on form 133 or 140 is always cancelled, approval is asked (action `EXPORT`), and the command is re-invoked once (10-second window, same command and same document). A document with no DocEntry (not yet added) is blocked. In the viewer window (10004100) approval is asked even if no document is known (`viewer|unknown`). For 10 seconds after a blocked export the PrintEvent is cancelled too (R4: Text), until another menu command is used. **Every other form is not guarded and the export passes through** (this is the cause of gap G1).

## 4. Probe (`Probe/`, project `GuardProbe`) and results
Read-only add-on; log in `%TEMP%\GuardProbe.log`; menu **Modules > Guard Probe** (dump menus, dump "printed" columns, toggle cancel print/layout events, toggle cancel menu commands matching `CancelMenuRegex`, re-invoke last cancelled command). It logs every MenuEvent with form type, title, DocEntry, DocNum. Run on production GLRI_PROD1 (B1 version 1000230, patch name not sent).

- **R1** PrintEvent has BeforeAction and ActionSuccess. MenuEvent has no success flag. PrintEventType is always preview, so classify by the last menu uid.
- **R2** Form 133 = A/R Invoice, 140 = Delivery. `DBDataSources.Item(0)` gives DocEntry and DocNum (empty on a blank form).
- **R3** `Printed` (Y/N) exists on the document header tables. Whether a real print sets it is not tested.
- **R4** Document form uids: 518 Page Setup, 519 Preview, 520 Print, 521 Preview Layouts, 522 Select Layout and Print; Send 3337/6657/6660/6659; Export 7176 PDF, 7172 Text, 7174 Unformatted, 7173 Image, 7175 XML, 7169 Excel, 7170 Word. Cancelling worked on 520, 521, 522, 3337, 7176, and 7172 (via PrintEvent). 7169/7170/7175 were not cancel-tested.
- **R5** The layout cannot be known at cancel time.
- **R6** Viewer window (type 10004100): Print is menu 520 only, with no document data.
- **R7** Not tested: re-invoke after cancel, Printed flag on a real print, viewer export/send, bulk Document Printing, grid export, Query Manager export, Auto Export PDF (menu 47628). No test company.
- **R8 (NEW, session 14, NOT yet obtained)** Nothing is known about reports opened from the Reports menus (Crystal layouts, financial reports), Query Manager, grids, the Crystal viewer toolbar. The probe has never been run on them. This is the single biggest missing fact.

## 5. Status (end of session 14)
**No Guard code has been confirmed compiled or working.** The user reported the runtime error `Invalid object name '@RG_ADMIN'` (table missing); `Store.cs` now shows a clear message for that. In session 14 the user reported (not yet reproduced with a log): outside the document forms the guard cannot tell what is being used, "report content types" do not work, and exports to any platform still run and succeed without a password.

**Session 15 test result (user, first real run):** the add-on runs. For **layout content type** (document layouts) the reprint password works; **layout export is "not working properly"** (symptom not yet described, Q-D). For **report content type** (main-menu reports) reprint password AND export do not work at all (expected: G1, G3, never probed). `Probe/` had **no `Program.cs`** (no `Main`), so the probe could not be built; added in session 15 (`Probe/Program.cs`, not compiled). `Guard/Program.cs` exists.

### 5A. Implemented vs not implemented
| Item | State |
|---|---|
| Table setup, authorizer form, approval dialog | Written, not verified |
| Reprint guard (A/R Invoice 133, Delivery 140) | Written, not verified |
| Export guard (A/R Invoice 133, Delivery 140, viewer 10004100) | Written, not verified |
| Export guard for any other form (Reports menu, financial reports, grids, Query Manager, other documents) | **NOT implemented** (passes through by design) |
| Reprint/export for other document types (Sales Order, Quotation, A/P, payments, ...) | **NOT implemented** (D19 limits to 133/140) |
| Gating by report/layout type (D7, `@RG_LAYOUT`) | **NOT implemented and not feasible as designed** (R5) |
| Export through toolbar buttons / context menus / ItemPressed (not menu events) | **NOT implemented, never probed** |
| Approval single-use enforced in the log (`UsedAt`), `ApprovalMinutes` | **NOT implemented** (in-memory 10 s pass only) |
| Approver list and remove-admin button | Offered, not decided |
| Read-only log form, B1 authorization guide, auto-start for all users, tests | Not started |
| Archive of the old broker work (section 6) | User action, not confirmed |

### 5B. Gap analysis from reading the code (session 14, static reading only, nothing run)
| # | Finding | Where | Effect |
|---|---|---|---|
| G1 | **Allow-list, not deny-by-default.** `ExportGuard.OnMenu` returns with `bubble=true` for any form whose type is not 133/140/viewer (`else if (!ReprintGuard.IsCovered(form.TypeEx)) return true;`). | `Guard/ExportGuard.cs` | Every export from every other form runs freely. Matches the user's report. |
| G2 | **Command list comes only from document forms (R4).** Other forms may use other menu uids, toolbar buttons, context-menu items (RightClickEvent) or button presses (ItemEvent). The guard listens only to MenuEvent and PrintEvent. | `Guard/Program.cs`, `ExportGuard.cs` | Even with G1 fixed, unknown channels stay open until probed. |
| G3 | **Viewer attribution is stale.** `_previewed` is set when a covered document is previewed and never cleared. A report opened later from the Reports menu in viewer 10004100 is attributed to the last previewed invoice/delivery (wrong key, wrong count). If nothing was previewed, `doc == null` and `ReprintGuard.OnMenu` returns without monitoring: print is unguarded. Export uses `viewer\|unknown`. | `ReprintGuard.cs` (`_previewed`, `Allow`, `OnMenu`) | Reports in the viewer are either unguarded (print) or mis-keyed. Also can add a false print count to an invoice. |
| G4 | **No way to know what the "report content type" is.** R5: layout unknown at cancel time. The code never reads the viewer title, the opening menu path, or the RDOC layout. D7 table was never built. | whole design | Cannot do per-report-type rules. Possible partial substitutes (unverified): viewer form title, last menu path that opened the viewer, form type of the opener. |
| G5 | **Only invoice and delivery are "covered"** (`IsCovered`: 133, 140). | `ReprintGuard.cs` | All other document types are free for print/export. |
| G6 | **Approval not really single-use or time-limited in the data.** `UsedAt` never written; `ApprovalMinutes` unused. | `Store.cs` | Audit cannot prove an approval was consumed once. |
| G7 | **Fails open when the add-on is not running** (section 8). | by design | Users can bypass by the add-on not being started or being stopped. |
| C1 | **Design conflict.** D16 wants B1 native Print/Export authorizations removed for users; D12 wants same-screen approval that re-invokes the menu command (`ActivateMenuItem`). A command the user's B1 authorizations disable cannot be re-invoked for that user. | D12 vs D16 | Hard control (B1 rights) and approval-by-re-invoke cannot both be used on the same command without the add-on itself producing the file (archived broker direction). **Needs a decision (question Q2).** |
| C2 | **Unavoidable channels for a UI-API add-on:** Ctrl+C from grids, screenshots, direct SQL/ODBC/Crystal Designer against the database, DI API tools, other add-ons, Excel Report and Interactive Graph (if not routed through a menu event). | section 8 | Must be stated to management, not "fixed". |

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
### 7.0 Session 15 order (report content type first). Do these before the long table below.
| # | Step | Who | Depends on |
|---|---|---|---|
| S1 | Copy `Probe/Program.cs` into the `Probe` folder, build `GuardProbe` (x86), start it. Send compiler errors if any (Probe.cs has several "VERIFY" members: `PrintEvent`, `LayoutKeyEvent`). | user | - |
| S2 | Run probe procedure P1 (below) and send `%TEMP%\GuardProbe.log`. | user | S1 |
| S3 | From the log write result R8 in section 4: for the report viewer and the report parameter screen, which events fire (Menu / Print / Item), the uid or item id, whether `BubbleEvent=false` cancels it, whether re-invoke works. | Claude | S2 |
| S4 | Answer round 2 (section 13). | user | - |
| S5 | Implement D20 (own password): rework `Store.cs` / `Forms.cs` so the approval dialog checks the logged-in user's own password; add a "My password" form and an admin reset. | Claude | S4 (Q-B) |
| S6 | Implement the report guard: deny-by-default print and export on main-menu reports and the viewer, key = report identity (not a stale invoice, G3). | Claude | S3, S4 (Q-A, Q-C), S5 |
| S7 | Fix layout export (document forms). | Claude | S2 (delivery part), S4 (Q-D) |
| S8 | User tests S5-S7 and reports per command. | user | S5-S7 |

**Probe procedure P1.** Cancel toggles stay OFF (default), so the probe only logs and changes nothing in B1. Do each action once, in this order, and write down what you pressed:
1. Modules > Guard Probe > "Dump all menus to log".
2. Open Sales - A/R > Sales Reports > EDP > EDP Final Tr > 1. Final Tr Loading Tabulation. Fill the parameters, run it to the preview.
3. In the preview: press Print, then export to PDF, then Excel, then Word (toolbar buttons AND any File menu entries; say which one you used).
4. Open an A/R Delivery that was never printed. Preview the layout. Export to PDF, then Excel, then Word.
5. Close both. Send the whole `%TEMP%\GuardProbe.log`.

### 7.1 Long-term list (earlier plan; steps marked **(blocked)** wait for the answers in section 13)

| # | Step | Who | Depends on |
|---|---|---|---|
| 1 | Build `Guard` (x86), run **Set up tables** (preferably on a test company), send any errors. Without this nothing in sections 3 and 5 is confirmed. | user | - |
| 2 | Confirm the baseline on invoice and delivery: first print free; second print asks approval; approval prints once; export blocked then works once after approval. Report each result per command uid. | user | 1 |
| 3 | **Run `GuardProbe` on non-document channels** (R8). Turn on `CancelMenuRegex` = `print\|preview\|export\|pdf\|mail\|send\|excel\|word`, keep `LogItemPresses=true`. For each case below do the action once and send `%TEMP%\GuardProbe.log`: (a) a Crystal report from the Reports menu: preview, print, export from the viewer toolbar; (b) a financial report (e.g. Trial Balance): export/print; (c) Query Manager result: export; (d) a grid right-click export; (e) another document type (Sales Order): print, export; (f) Document Printing (bulk); (g) Excel Report and Interactive Graph. Note exactly which B1 menu path you used. | user | 1 |
| 4 | From the log, build a **table of channels**: opener, form type, menu uid or item id, whether MenuEvent/PrintEvent/ItemEvent fires, whether `BubbleEvent=false` cancels it, whether re-invoke works. Put it in section 4 as R8/R9. | Claude | 3 |
| 5 | Decide the **architecture** (Q2, conflict C1). **(blocked)** | user | answers |
| 6 | Change `ExportGuard` to **deny-by-default**: any command in the channel table is blocked on any form; key = document key if known, else `form type\|title\|user`. Log form type and title with the approval. **(blocked)** | Claude | 4, 5 |
| 7 | Fix the viewer attribution (G3): clear `_previewed` on viewer close and on every non-document viewer; for a report in the viewer use the opener (menu path) or viewer title as key; stop counting prints against a stale invoice. **(blocked)** | Claude | 3, 4 |
| 8 | Decide what "report content type" means and what rule applies per type (Q3, Q4). Implement only what the probe shows is knowable (G4). **(blocked)** | user + Claude | answers, 4 |
| 9 | Extend covered document types beyond 133/140 (G5) once the object-type list is given. **(blocked)** | user + Claude | Q5 |
| 10 | Write approval `UsedAt` and use `ApprovalMinutes` (G6). | Claude | 6 |
| 11 | Confirm D19 and D9; decide approver list options (a/b/c below). | user | - |
| 12 | Log list form (D17). | Claude | 6 |
| 13 | B1 authorization guide, auto-start for every user, honest limits text for management (section 8). | Claude + administrator | 5 |
| 14 | Pilot on one company; review logs for gaps. | user | 6-10 |

**Approver options offered:** (a) current rule plus approver list and remove-admin button (recommended); (b) each approver limited to certain users; (c) approvers can appoint approvers.

## 8. Limits that must be stated honestly
- If the add-on is not running, B1 prints and exports normally and nothing is logged.
- Anyone with database access can read or alter the guard tables and history.
- **Outside invoice and delivery forms nothing is guarded today** (G1, G5). Reports, grids, Query Manager, PDF printers and Auto Export PDF (menu 47628) are not guarded.
- Cancel was tested by the probe only for 3337, 7176 and 7172; the other export/send commands are untested.
- Viewer printing may check the wrong document when several previews are open or after an earlier preview (G3), and counts even if the print is then cancelled.
- Bulk Document Printing and other untested routes may bypass the guard.
- Screenshots, Ctrl+C from grids, direct database/Crystal Designer access cannot be prevented by a UI-API add-on (C2).
- An authorizer's password is set by the administrator, who therefore knows it.
- A B1 superuser can stop or remove the add-on.

## 9. Repository map
| Path | Purpose |
|---|---|
| `CLAUDE.md` | this file |
| `Guard/` | the add-on (section 3) |
| `Probe/` (project `GuardProbe`) | diagnostic probe: `Probe.cs` (logic), `Program.cs` (entry point, added s15), `App.config`, `GuardProbe.csproj`, `GuardProbe.sln` |
| branch `archive/broker-b3` | sessions 1-6 |

## 10. Verify list for the user
B1 patch level; B1 client is 32-bit; a test company (none today, probe ran on production); who may register add-ons; document types in scope beyond invoice and delivery; which B1 authorizations exist for export/print in this version (do not assume names, read them from Administration > System Initialization > Authorizations).

## 11. Decision log
- s1-s5 (2026-12-14..15): hybrid broker design (archived).
- s6 (2026-12-16): review, 27 findings; user questioned the complexity.
- s7: direction changed to the Guard add-on (D1-D18).
- s8-s9: probe results; D19 proposed.
- s10-s12: Guard written; D10 changed; D19 assumed.
- s13: ExportGuard added.
- s14 (2026-12-17): user states export must be controlled outside document forms and for any export platform; gap analysis G1-G7, conflict C1 recorded; no code changed; questions in section 13.
- s15 (2026-12-17): user answered Q1-Q4: add-on runs, layout reprint works, report content type does not; approval simplified to the user's own password (D20); report content type first (D21); `Probe/Program.cs` was missing and was added.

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

### Session 13 - export guard
Asked: proceed to the next task. Done: added `Guard/ExportGuard.cs`; wired it in `Program.cs`; in `ReprintGuard.cs` an approval now applies only to the same document (D11). Decisions (Claude, to be confirmed): exports guarded on invoice and delivery only; unadded documents blocked from export. Not compiled against the SAP SDK and not run.

### Session 14 - 2026-12-17 - gap analysis (this entry)
Asked (user, Taglish): put everything in one file for documentation including what is not implemented; list next steps in order; be analytical and ask questions. Reported problem: the guard cannot determine anything outside the document modules; "report content types" do not work; exports to any platform still run and succeed without a password.
Done: read all files in `Guard/`, `Probe/`, `CLAUDE.md` (plus archived `Broker/`, `Reports/` only for context). Found G1-G7 and conflicts C1-C2 (section 5B). Rewrote sections 1, 2 (D7, D13, D16 notes), 3, 4 (R8), 5, 7, 8, 10, 11 and added section 13. **No code changed. Nothing compiled or run.**
Files: `CLAUDE.md` only.
Decisions: none taken. Recommendations recorded in section 13.
Open: all questions in section 13; build/test results (steps 1-2); D9, D19; approver options.
Next: step 1, 2, 3 (user), then step 4 (Claude).

### Session 15 - 2026-12-17 - answers to round 1, probe entry point
Asked (user): answered Q1-Q4 (see below); asked for a `Program.cs` ("nowhere found"); asked to do report content type first.
Answers: Q1 add-on runs; layout content type gets the reprint password; layout export "not working properly"; report content type: export and reprint password not working. Q2 (architecture) not answered literally: user asked to simplify to ONE password per user, no authorizer (D20); Claude assumes option (a), everyone keeps native B1 rights and the add-on gates, unless told otherwise. Q3 report path: Sales - A/R > Sales Reports > EDP > EDP Final Tr > 1. Final Tr Loading Tabulation. Q4 the user's definition of the two content types (see section 1; ambiguous, confirm in Q-A).
Done: found that `Probe/` had no entry point; added `Probe/Program.cs` (not compiled). Updated this file (sections 1, 2 D20/D21, 5, 7.0, 9, 11, 13). **No Guard code changed.**
Files: `Probe/Program.cs` (new), `CLAUDE.md`.
Decisions: D20, D21. Not decided: how users set their password (Q-B), what "reprint" means for a report (Q-C).
Open: round 2 below; Q5-Q7 of round 1 deferred until report content type works; Q8 answered by default (probe cancel toggles are OFF unless switched on).
Next: S1, S2 (user), then S3 (Claude).

## 13. Open questions
### Round 2 (session 15, unanswered, recommended answers in brackets)
- **Q-A Terms.** Is this right? *Layout content type* = layouts of a document, opened from inside a document module (Delivery, A/R Invoice). *Report content type* = reports opened from the main menu with no document behind them (your EDP path). Your message said both ways round, so please confirm or correct. [My reading as written in section 1.]
- **Q-B Own password.** One password per user, used for both reprint and export? How is it set: (i) the first time a user needs it he types a new password himself, changing it later needs the old one, an administrator can reset it, 5 wrong attempts lock it until reset; (ii) the administrator assigns the first one. [(i). Note: with (i) a user who never set one can create it at that moment, which makes it a confirmation, not a restriction. If you want a real restriction, use (ii).]
- **Q-C What is a "reprint" of a main-menu report?** A report has no DocEntry, and the same report is run with many parameters (parameters are not readable at cancel time). Options: (a) every print and every export of a report asks for the password, no history; (b) first print of a given report by a given user per day is free, later ones ask; (c) by parameters (not feasible). [(a): simplest and it cannot be fooled by changing parameters.]
- **Q-D Layout export symptom.** On a Delivery or A/R Invoice layout, what exactly happens when you export? (1) it exports with no password window; (2) the password window appears, you approve, nothing exports; (3) it appears twice or loops; (4) only some formats fail. Tell me per format: PDF, Excel, Word, Text, e-mail/send. [Whatever you see; the probe log in S2 step 4 will show the rest.]

Round 1 items Q5 (other document types), Q6 (channels in scope), Q7 (superuser exempt) wait until report content type works.

### Round 1 (session 14): Q1-Q4 answered in session 15, Q5-Q7 deferred, Q8 see session 15 log. Original text:
- **Q1** Does the invoice/delivery guard already work for you (steps 1-2), or has it never run? [Needed first: if the core mechanism does not run, fixing scope is premature.]
- **Q2** Hard control or deterrent plus audit? (a) add-on only, everyone keeps native B1 rights, add-on gates by approval; (b) B1 authorizations removed for users, exports done only through an add-on-produced file (large build, close to the archived broker); (c) hybrid. [Recommend (a) now, with B1 authorizations only to hide channels the probe shows cannot be cancelled. State C2 and G7 to management.]
- **Q3** What exactly did you try outside the modules? Name the menu path and the layout or report (for example Reporting > ... > ...), and what you expected to see (dialog) versus what happened. [Needed to reproduce; the probe log of step 3 is the proof.]
- **Q4** What is "report content type" to you: the report name, the layout type in Report and Layout Manager, the B1 menu it was opened from, or the kind of data (financial, sales, HR)? And should the rule differ by type (for example payroll/financial always need approval, others free)? [Recommend one rule for all non-document reports: every export needs approval, print is free, because the type is not knowable at cancel time (R5).]
- **Q5** Which document types are in scope for reprint and export besides A/R Invoice and Delivery (Sales Order, Quotation, A/P Invoice, Incoming/Outgoing Payment, Journal Entry, others)? [Give the list; each needs its form type probed, not guessed.]
- **Q6** "Export to any platform": confirm the list you mean: PDF, Word, Excel, Text/CSV, XML, Image, e-mail/send, print to a PDF printer, copy from grid, Query Manager export, Excel Report and Interactive Graph, Auto Export PDF. Which are mandatory and which may be declared out of scope? [Mandatory: everything with a menu or print event; out of scope: Ctrl+C, screenshots, direct database access.]
- **Q7** Are B1 superusers exempt from approval? [Recommend not exempt, but document that a superuser can stop the add-on.]
- **Q8** Is a test company available now, or must the step 3 probe run on GLRI_PROD1 again? [Probe only cancels when toggled; run with cancel OFF first to collect uids, then ON in a quiet period.]