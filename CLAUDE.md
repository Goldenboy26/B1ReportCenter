# CLAUDE.md - SAP B1 Report Center / Report Security Manager

**The single documentation file for the whole application.** It replaces the former README.md, Architecture_Review.md, Implementation_Plan.md, Docs/README_DesignPack.md, Broker/README.md and the add-on README. Read it first. Write for a reader with no chat history: facts and file paths, no "as discussed earlier".

**Rules for every session (LLM or human):**
1. At the end of EVERY session append an entry to section 14 (asked / done / files / decisions / open / next) and refresh section 6 (status).
2. Say "not compiled / not run" until the user reports a real build or test. Nothing in this repository has ever been compiled (the authoring sandbox has no Windows, SAP SDK, Crystal, SQL Server or C# compiler; only bracket-balance checks are done).
3. Deliver only the files that changed, not the whole zip (user preference). Keep one file per concern; do not create new README/notes files, extend this one.
4. Never guess DLL paths, column meanings or Crystal parameter names. Ask for Phase 0 probe output.

---

## 1. Goal (PRD summary)
A controlled Report Center inside SAP Business One 10.0 (SQL Server only) that replaces ad-hoc Crystal report handling:
- Discover reports from `RDOC`, show the `RDOC` title; keep standalone reports apart from document layouts. Reports whose `Author` is `System` are never listed.
- Dynamic typed parameter inputs (text, number, date/time, bool, single/multi/range) built from server-provided metadata.
- Report-level permissions, **default deny**, checked server-side on every VIEW / PRINT / REPRINT / EXPORT / DOCLAYOUT request.
- Controlled preview: ordinary workstation users never receive `RDOC.Template` or a `.rpt` file.
- Print vs reprint gate (deterministic instance key, serialized decision, reprint credential).
- **Per-user report password (session 5):** every user chooses ONE password for himself (e.g. jomar = password123, jesse = pass231), valid for all reports. It signs him in to the Report Center and is asked again when he opens a document that was already printed.
- Password-protected export (Office/PDF encryption, encrypted ZIP for CSV/TXT/TAB), verified unreadable without the password. (Phase B4, not started.)
- Tamper-evident audit (hash chain); never store passwords or report data.
- Multiple company databases, allow-listed.

## 2. Architecture (decided)
Thin **SAP B1 UI API add-on (x86)** + server-side **Report Security Broker (x64 Windows, Windows Service / console)**, HTTPS between them.

```
WORKSTATION (untrusted)                    TRUSTED SERVER
 B1 client + "Reports" add-on   HTTPS      Report Security Broker
  - report list (paged)        ───────►     identity, authorization (default deny)
  - parameter form             ◄───────     RDOC reader, Crystal x64 (bounded queue)
  - page-image viewer                       print gate -> Windows spooler, export (B4), audit
  - Print / Export requests                       │ least privilege
                                         ┌────────┴─────────┐
                                  B1 company DB(s)     B1_ReportSecurity (schema RSM)
                                  RDOC / OUSR / data   policy, sessions, print/export history, audit
```
- **Add-on** = presentation only: no Crystal runtime, no DB/report credentials, no `.rpt`, no authorization decisions. Every value from the workstation (company, user, DocCode, parameters, printer, export format) is untrusted.
- **Broker** = identity verification, authorization, template reader (server only), Crystal execution behind a queue (max 3 concurrent: embedded-engine limit), print gate, export protection, audit.
- Hybrid delivery chosen by the user: Phase A native launcher first, broker phases B0-B5 after. The add-on keeps an **"Open in B1 (interim)"** button that activates the native B1 menu entry.

### Identity
**Since session 5 (default `LoginMode=ReportPassword`) the user signs in with his own REPORT PASSWORD**, the one he chose in the add-on's "Report Password" form (stored as PBKDF2 hash in `RSM.UserCredentials`, lockout and expiry as before). The user code is read from the B1 connection by the add-on and must exist in the company's `OUSR`; the broker issues the token only if the report password matches. His **B1 password is asked only in the Report Password form** (once, to choose or reset the password; DI API logon, not stored, own throttle). `LoginMode=B1Password` restores the old behaviour. Trade-off to state to management: the report password is a second secret per user, so a person who knows a colleague's report password can sign in as him; it is as strong as the password the user picks (minimum length `ReportPasswordMinLength`).

Old text (still true for `LoginMode=B1Password` and for the set-password form): the broker re-authenticates the user against B1 with the user's **own B1 password over TLS** (current code: DI API logon on a dedicated STA thread, closed at once; DI API is not multithreaded). A client-supplied user code or shared secret is never proof. Windows/AD identity mapped 1:1 is the preferred alternative if B1 supports it; Service Layer basic auth is not assumed secure. **Licence/session impact of the DI logon is UNVERIFIED.** The broker issues an HMAC token (`TokenMinutes`, default 30); the add-on keeps it in memory only.

### Report execution flow (B2)
Login (report password) -> `GET /api/reports` (authorized, active only) -> user picks a row -> `GET /api/reports/{code}/schema` (broker reads the server-side template) -> add-on draws the typed parameter form -> `POST .../render` -> broker validates parameters again, runs Crystal (queue), PDF in memory, PNG pages in memory -> `GET /api/renders/{id}/pages/{n}`. The `.rpt` and the PDF never reach the client. Renders live `RenderMinutes` (default 10), max 5 per user.
**Already-printed gate (session 5):** right after the render the broker reads `usp_PrintState` for (company, report, parameter fingerprint). If the document was already printed and `ReprintRequiresCredential` is on, the render is stored **locked**: `POST /render` answers `locked:true`, pages return 404 and print/print-info refuse it until the owner calls `POST /api/renders/{id}/unlock {password}` with his report password. Unlocking marks the render, so Print does not ask a second time. If the print state cannot be read, the render fails (fail closed).

### Print / reprint model (B3, see 9.4)
Instance key = SHA-256(company | docCode | parameter fingerprint) for standalone reports (document layouts would use object type + document key; not supported yet). Never keyed by session. The first-print/reprint decision is made inside one SQL transaction holding an application lock on the instance key.

## 3. Decisions and preferences (do not re-litigate without a reason)
- Hybrid plan (native route now, broker later). Broker runs on the SQL Server or B1 server. **SQL Server only** (2016 SP1+, uses `CREATE OR ALTER`).
- Identity: option (a) above.
- Add-on targets **x86** (SDK path `Program Files (x86)`); the original csproj said x64 while the README said x86; session 2 set x86. **Re-confirm the real B1 client process bitness.** Broker is x64.
- Never infer report type: `TypeCode` meanings and layout->object-type mapping come only from Phase 0 probe data (`RSM.DocumentTypeMap.RdocTypeCode`, config `StandaloneTypeCodes`). Unmapped = `Unknown` (refused unless `RenderUnknownKind=true`).
- Never assume parameter names such as `DocKey@` / `ObjectId@`.
- Document-layout printing: open question (full broker replacement vs leave standard B1 document printing and gate only standalone reports). B2/B3 refuse document layouts (501).
- Export libraries must be **free forever** (user: no commercial licences). `Docnet.Core` (PDFium wrapper) is used for PDF->PNG and is **pending the user's licence/API approval**.
- Document-layout handling: user has no preference ("whatever is easy").
- UI preferences (user): Author "System" hidden (config `HiddenAuthors`, default `System`, empty Author still shown); no parameter table, default-value table or "Reload Parameters" button in the Report Center list; the list table fills the whole maximized form (Description takes spare width); Open goes to a custom per-report form; list is paged; the picked row stays highlighted.
- Report password (session 5, user flow): one password per user for all reports, **chosen by the user**, not the B1 password and not assigned by an administrator (the admin assign/reset still exists for emergencies). Asked (a) at sign-in to the Report Center, (b) when the document being opened was already printed. The Report Password form needs the B1 password once as proof of identity. The reprint right (`CanReprint`) is still checked separately at Print.
- Wording honesty: "sent to spooler", never "paper printed"; a page-image preview cannot stop screenshots; B1 native print/export cannot be fully intercepted (use B1 authorizations + menu removal and state the limit to management).

## 4. Security invariants (acceptance criteria)
1. Workstation users never get `RDOC.Template` / `.rpt` / the PDF.
2. The broker never trusts client company/user/report/permission/SQL/connection string/type mapping/printer.
3. Permission re-checked server-side per request; any security-DB failure **fails closed**.
4. Parameters type-checked, size-limited and applied to the main report **and** subreports.
5. No two successful first-print decisions for one instance (transaction + application lock; the unique index alone is not enough).
6. Exports verified unreadable without the password before release (B4).
7. Audit has enough for review without passwords or report data.
8. SQL: parameters for values, allow-listed identifiers only. Embedded Crystal: max 3 concurrent requests per process: queue; evaluate SAP Crystal Server if more is needed.

## 5. Limits that must be stated honestly
- Page images stop the user receiving the `.rpt`, not screenshots or transcription.
- B1 standard print/export is outside the broker's control; a user with DI API, Service Layer, SQL or file access can bypass UI-only restrictions.
- The spooler state is best-effort evidence; B3 records only "sent to spooler".
- Crystal runtime metadata does not expose every dynamic/cascading list of values.
- The hash-chained audit is tamper-evident for ordinary use, not tamper-proof against a DB owner who recomputes the chain: export chain checkpoints to an independent location if strong integrity is needed.
- Capacity/licensing gate: the embedded Crystal engine allows 3 simultaneous user requests; `13.0.4000.0` is only the version seen in the supplied project, not proof of support or server licensing. Verify support pack, x64 runtime, Windows Server version, DB driver and licence category together before production.

## 6. Status (as of 2026-12-15, end of session 5)
**Add-on: nothing compiled or run. Broker (session 5 check):** the broker files except `CrystalRenderer.cs` and `PageRasterizer.cs` (Docnet) were compiled with the Mono C# compiler against stubs and `--selftest` printed ALL PASSED (49 checks, 6 new). That proves syntax and the pure rules only; no database, B1, Crystal or printer was involved. Session 4 left a compile error in `B2Tests.Run` (a stray `return` and an undefined `bad`); fixed.
| Phase | State |
|---|---|
| 0 Phase0Probe (read-only feasibility probe, net48 x64) | Written in session 1; **not run; its source is not in the current package** (ask the user to resend if needed). Blocks parameter mapping and report-type mapping. |
| A native launcher add-on | Written; superseded in UI by B2 forms; menu index is still used for authorization of the list ("what B1 offers this user"). |
| B0 security core (login, token, credentials, audit, authorization) | Written. Login throttle is in memory (must become persistent). |
| B1 catalog + admin API | Written. No admin screens; no token revocation/rotation. |
| B2 server-side render + viewer + paging | Written (session 3). Needs Phase 0 data, Crystal x64 runtime, Windows server, Docnet approval. |
| B3 print / reprint gate | **Written in session 4**: `usp_BeginPrint`, `usp_PrintState`, `PrintService`, `WindowsSpooler`, endpoints, viewer print UI. |
| B3.1 report password + already-printed gate | **Written in session 5** (`CredentialService.SetOwnAsync`, `LoginService` modes, `RenderService` lock/unlock, `ReportPasswordForm`, viewer gate row). |
| B4 protected export | Not started. |
| B5 security / ops release | Not started. |

**Verify at first build (VERIFY marks in code):** `SAPbouiCOM.Framework` namespace vs `SAPBusinessOneSDK.dll`; `fs_Maximized`; `et_FORM_RESIZE`; `GridColumn.Width`; `EditText.IsPassword`; `PictureBox` showing PNG; `ComboBox` bound to a user data source; `Grid.CommonSetting.SetRowBackColor` row base (1-based assumed, constant `BackColorRowBase`); `Grid.Rows.SelectedRows.Add`; `Application.SBO_Application.MessageBox`; Crystal `ParameterField.DiscreteOrRangeKind`/export calls; Docnet.Core API; `PrintDocument` page placement (`HardMarginX/Y`, landscape).

## 7. Repository map
Package layout (unzipped): `CLAUDE.md`, `Docs/`, `Broker/`, `Reports/`. Files from the last delivery were flat and had name collisions (two `App.config`, two `Program.cs`, two `README.md`); the add-on's two were prefixed `mnt_user-data_outputs_changes_Reports_`. **Put each file in its project folder:**

| Folder / file | Purpose |
|---|---|
| `Docs/01_B1_ReportSecurity_Create.sql` | RSM schema (12 tables), hash-chained audit, roles, `usp_AppendAudit`, `usp_CheckPermission`. Run first. |
| `Docs/02_B1_ReportSecurity_B1.sql` | `usp_ListAuthorizedReports` (must mirror VIEW logic of `usp_CheckPermission`). |
| `Docs/03_B1_ReportSecurity_B3.sql` | **B3**: config seeds, `usp_BeginPrint`, `usp_PrintState`. Session 5 needs **no new SQL**. (The `Docs/` folder was not in the package received at the start of session 5; keep your copy.) |
| `Broker/` (x64 net48, `B1ReportSecurity.Broker.csproj`) | B0: `Settings, SqlDb, Crypto, Identity, CredentialService, AuthorizationEngine, AuditWriter, Contracts`. B1: `ReportCatalog, AdminService, ApiHost`. B2: `TemplateStore, CrystalRenderer, ParameterValidator, ExecutionQueue, PageRasterizer, RenderModels, RenderService`. B3: `PrintService` (also holds `WindowsSpooler` and `PrintStateQuery`, the read of `usp_PrintState` shared with `RenderService`). Host: `Program.cs` (composition root, `--selftest`, Windows service), `App.config`. |
| `Reports/` (x86 net48 add-on, `Reports.csproj`, `Reports.sln`) | `Program.cs` (composition root + menu "Report Center" under Modules), `ReportManagerForm.cs` (paged list), `ReportViewerForm.cs` (per-report form), `ReportPasswordForm.cs` (**session 5**: the user chooses his report password), `BrokerClient.cs`, `AppSettings.cs`, `App.config`, `ReportRepository.cs` (RDOC query + hidden authors), `MenuCatalog.cs` + `AuthorizationService.cs` (B1 menu index = what the user may launch), `ReportExecutionService.cs` (`CanOpen`, `Launch` = native route), `UserContextService.cs`, `B1Sql.cs`, `Models.cs`, `ReprintWorkflowService.cs` (note string only). |

Design interfaces live in `Broker/Contracts.cs`. `IPrintGate`/`PrintInstance` there are the original design sketch; B3 is implemented by the concrete `PrintService` and does not implement them (they can be deleted).

**Cleanup (session 4). Delete these; their content is in this file:** `README.md`, `Architecture_Review.md`, `Implementation_Plan.md`, `Docs/README_DesignPack.md`, the broker `README.md`, the add-on README, and `Docs/Contracts.cs` (older duplicate of `Broker/Contracts.cs`, lacks `IsAdminAsync`). `Docs/Docs/` nesting in the old zip is accidental: keep `Docs/` flat.

## 8. Report Center add-on (what it does now)
**List form (`ReportManagerForm`)**: built in code with the UI API, one instance. Search + Refresh; `Search` uses the cached menu index, `Refresh` rebuilds it (walking the B1 menu tree is slow; it is built once at add-on start when `PreloadMenus=true`). The form is shown first, then data loads. One SQL query (hidden authors excluded) -> in-memory filter by what the user's B1 menu offers -> **only one page** (`PageSize`, 10..200, default 50) is written into the grid inside `Freeze` (per-cell UI calls were the slow part). Columns: Report Code, Report Name, Description (RDOC `Notes`), Author, Layout Type (RDOC `TypeCode`). Form maximized/sizable; `Layout()` on resize; Description takes the spare width. Button **Report Password** opens the password form. Pager `<< < > >>` with "Page x / y (from-to of n)". Click = **pick**: Open Report enabled and the row is highlighted twice (B1 row selection + background colour `HighlightColor` light blue, so it stays visible without focus). The pick survives search/refresh when the report is still listed (jumps to its page) and survives paging back; if the picked report is on another page it is forgotten. Double-click = pick + open. If the open check fails, the list reloads (menu may have changed).

**Viewer form (`ReportViewerForm`)**: one per report code. Re-checks `ReportExecutionService.CanOpen`. Steps: sign in with the **report password** the user chose (kept only for the call, field cleared; button "Set / forgot password" opens the password form) -> schema -> one row per parameter (max 12) with a hint of the expected format, `*` = required, ranges get From/To, multi values separated by `;` -> Run -> page image (PNG to a temp folder deleted on close) with prev/next. ****Already printed (session 5):** if the broker answers `locked`, the preview and page buttons are hidden and a row appears next to Run: "Already printed. Report password:" + Continue. A correct password shows the pages; a wrong one keeps it closed. Running again with other parameters hides the row.
**Print (B3):** after a render the add-on asks the broker for print info (allowed printers, whether the instance was already printed). Printer combo; "Reprint password" field appears only if the broker says a reprint needs it; Print asks for confirmation, sends `printer` (+ password) and shows "sent to the spooler ... does not confirm that paper came out"; the print info is reloaded afterwards. Print is disabled when the broker lists no printer. Export stays disabled until B4. "Open in B1 (interim)" is always available.

**Add-on config (`Reports/App.config`)**: `RdocCodePrefix` (RCR), `PageSize`, `PreloadMenus`, `BrokerUrl` (https only; plain http only for `http://localhost` with `AllowPlainHttpLoopback=true`), `HiddenAuthors` (';' list), `MenuUidPattern`, `MenuMap`. The add-on has no Crystal, no template code, no DB login for RSM. Log: `%TEMP%\Reports.log`.

## 9. Broker
### 9.1 API (HTTPS, bearer token except login; identity only from the token)
| Method + path | Purpose |
|---|---|
| `POST /api/login` {company,user,password} | `password` = the user's report password (`LoginMode=ReportPassword`) or his B1 password (`B1Password`); issue token |
| `POST /api/report-password/set` {company,user,b1Password,newPassword} | **session 5**, no token: proof = B1 password (DI API, own throttle); sets or replaces the user's report password; 400 = policy text, 403 = user not registered |
| `GET /api/reports?search=` | authorized active catalog (`usp_ListAuthorizedReports`) |
| `GET /api/reports/{code}/schema` | parameter schema (VIEW required) |
| `POST /api/reports/{code}/render` {params} | validate, execute, keep pages; answers `locked`, `alreadyPrinted` |
| `POST /api/renders/{id}/unlock` {password} | **session 5** opens a locked render with the owner's report password; 403 wrong/locked/expired, 404 other owner |
| `GET /api/renders/{id}/pages/{n}` | PNG page (owner only; others get 404) |
| `GET /api/renders/{id}/print-info` | **B3** printers, alreadyPrinted, needsPassword |
| `POST /api/renders/{id}/print` {printer, reprintPassword?} | **B3** gate + spool; returns `status:"SentToSpooler"` |
| `POST /admin/users`, `/admin/permissions`, `/admin/sync` | admin only (re-checked server side, audited) |
Errors never carry internals; 64 KB body cap; HTTPS required (bind cert with `netsh http add sslcert ...`).

### 9.2 Components
`TemplateStore` reads `RDOC.Template` server side (needs SELECT on RDOC; assumes raw `.rpt` bytes, magic-checked). `CrystalRenderer` is the only Crystal-dependent file (temp file only while open, broker-set logon on main report and subreports, schema, value application, PDF export). `ParameterValidator` is typed/size-limited/schema-bound and writes a SHA-256 fingerprint to `RSM.ExecutionSession` (values are not stored). `ExecutionQueue` clamps concurrency to 1..3, bounded wait list, wait timeout. `RenderService` gate = VIEW permission + active catalog entry + kind policy + template format check. **B3 change:** the render keeps the PDF in broker memory (never sent) so printing can rasterize at print resolution; it dies with the render.

### 9.3 Broker config (`Broker/App.config`)
`RsmConnection`, `B1DbConnectionTemplate`, `AllowedCompanies`, `B1Server`, `B1DbServerType`, `TokenKeyFile`, `ListenPrefix`, `AllowPlainHttpLoopback`, `RdocCodePrefix`, `StandaloneTypeCodes`, `MaxConcurrentCrystal`, `MaxQueuedReports`, `QueueWaitSeconds`, `CrystalServer`, `CrystalIntegratedSecurity`, `TempDir`, `TemplateMagicCheck`, `RenderUnknownKind`, `RenderMinutes`, `MaxPreviewPages`, `PreviewScale`, `TokenMinutes`, `LoginMaxFailures`, `LoginLockMinutes`, **`LoginMode`** (`ReportPassword` default, or `B1Password`), **`ReportPasswordMinLength`** (default 6, range 4..64; also applies to administrator assign/reset). **B3:** `AllowedPrinters` (';' list, exact Windows names; **empty = printing off**), `DefaultPrinter` (must be in the list), `PrintScale` (2.5), `MaxPrintPages` (200), `MaxConcurrentPrints` (2), `MaxQueuedPrints` (10), `PrintQueueWaitSeconds` (60). Reprint rules are in `RSM.Configuration`: `ReprintRequiresCredential` (true), `PrintPendingMinutes` (5).
Prerequisites: run the three SQL scripts; service account in role `RSM_Broker`; SELECT on `OUSR` and `RDOC` in each allowed company; 64-bit DI API; Crystal x64 runtime + licence confirmed; .NET Framework 4.8; printers installed and reachable by the service account.

### 9.4 Print gate (B3) step by step
1. Find the render (owner + expiry); no parameter fingerprint = refuse (409).
2. Resolve the printer: must be on `AllowedPrinters` AND installed on the broker host (empty request = `DefaultPrinter`); else 400.
3. `PRINT` right via `usp_CheckPermission`. A render that is still locked (already printed, password not entered) never gets here: `TakeForPrint` returns nothing for it (default deny; denial audited).
4. `usp_PrintState` (read-only): already printed? If yes check `REPRINT`; if the policy needs the credential and a password was sent, validate it with `CredentialService` (PBKDF2, lockout), **unless the render was unlocked with the report password, then it counts as given (session 5)**. A missing password is not sent to the validator (so it cannot lock the account).
5. `usp_BeginPrint` (transaction + `sp_getapplock` on the instance key): abandoned `Requested` rows older than `PrintPendingMinutes` become `Failed`; a pending `Requested` row = **Busy** (409); a `Completed` row = reprint (needs `CanReprint`, and credential if required, else a Denied row is written); otherwise first print. A `Requested` row is inserted **before** anything is sent. Step 4 is only a preview of the decision: the proc decides, fail-closed.
6. Rasterize the kept PDF at `PrintScale`, hand pages to `WindowsSpooler` (System.Drawing.Printing, no UI, fit to page, landscape per page) inside the print queue.
7. Update the row `Completed` with reason "Sent to spooler: <printer>" (or `Failed`), write the audit row (`Print` / `Reprint`, Success/Denied/Failed). "Completed" means **sent to spooler**.
Not implemented from the original plan: spooler job id and terminal-state tracking (WMI/PrintQueue), copies > 1, document-layout instance keys.

## 10. Database (B1_ReportSecurity, schema RSM)
Tables: `Users, Administrators, Reports, UserReportPermissions, UserCredentials, CredentialHistory, DocumentTypeMap, ExecutionSession, PrintHistory, ExportHistory, Configuration, AuditLog` (append-only trigger + hash chain). `PrintHistory`: `UX_RSM_Print_First` allows one `Completed` first print per (company, docCode, instance). `PermissionScope` config (`Company` or `Shared`) must behave identically in `usp_CheckPermission` and `usp_ListAuthorizedReports`. Roles: `RSM_Broker` (SELECT/INSERT/UPDATE, no DELETE, execute), `RSM_AuditReader`; ordinary SAP users and the add-on get nothing. `DocumentTypeMap` is seeded with common object types but `RdocTypeCode` stays NULL until measured. SQL scripts are rerunnable.

## 11. Test checklists
**B1:** (1) run 01, 02 in non-prod; (2) `B1ReportSecurity.Broker.exe --selftest` -> ALL PASSED; (3) default deny: unregistered user gets an empty catalog, registered without grants empty, `CanView` only granted, superuser/administrator all active; (4) Company vs Shared scope identical in both procs; (5) non-admin `/admin/*` -> 403 + `AccessDenied` audit, tampered/expired token -> 401; (6) stop SQL -> empty list, admin calls fail; (7) removed RDOC layout becomes inactive; (8) `%`, `_`, `[` in search are literal.
**B2:** queue at 1/2/3/4+ simultaneous renders (4th waits); typed validation rejects bad date/number/range/unknown key; subreport parameters applied; no `.rpt`/PDF bytes in responses and no template file left in `TempDir` or workstation temp; another user's render id -> 404; Docnet pages correct.
**B3:** run `--selftest` (instance key and printer allow-list tests); empty `AllowedPrinters` -> Print disabled; user without `CanPrint` -> 403 + audit; first print -> `Requested` then `Completed`; second print of same parameters -> needs `CanReprint` (+ password); **fire two simultaneous first prints for one instance: exactly one `Go`, the other `Busy`**; wrong reprint password increments the credential lockout, empty password does not; printer not on the list or not installed -> 400; kill the broker between `Requested` and `Completed` -> the row becomes `Failed` after `PrintPendingMinutes` and a new first print is possible; PDF never leaves the broker; wording in UI/audit says "sent to spooler".

**B3.1 (session 5):** run `--selftest` (6 password-policy checks); user without a report password: sign-in fails with the generic message and the Report Password form is offered; Report Password form: wrong B1 password -> 401 and counted by its own throttle (5 failures lock it), too short / equal to user code -> policy text, user not in `RSM.Users` -> 403 text, success -> sign in with the new password works, the old one does not; sign in as jesse with jomar's password -> refused; 5 wrong sign-ins lock the credential (`Credential locked`); run a report never printed -> pages shown, no password asked; print it, run the SAME parameters again -> locked, pages 404 before the password, wrong password 403 and counted, right password -> pages, Print needs no second password; run with other parameters -> not locked; unlocked render of user without `CanReprint` -> Print 403 "not authorized to reprint"; another user's unlock -> 404; stop SQL after render -> render fails (fail closed); `LoginMode=B1Password` still works.

## 12. Next plan
1. **User:** run `Phase0Probe` on a test machine and send `Phase0_Report.txt` (needed for parameter mapping and kind mapping); build broker (x64) and add-on (x86) on Windows and send compile errors; confirm Docnet.Core licence; confirm Crystal runtime/licence; confirm B1 client bitness.
2. Fill `StandaloneTypeCodes` / `RSM.DocumentTypeMap` from the probe; sync the catalog (`/admin/sync`); grant permissions.
3. **B4 protected export:** select free-forever libraries for Office and PDF encryption; encrypted ZIP for CSV/TXT/TAB; re-open every file without the password and reject; store only password hashes/salts; audit format, method, verification result, size.
4. **B5:** penetration-style tests of tampered company/user/report/document/parameter/printer values; separate unauthorized VIEW/PRINT/REPRINT/EXPORT/DOCLAYOUT tests; bypass tests (native menus, DI API, Service Layer, SQL, files); certificate, service-account ACLs, key rotation, backup, monitoring; audit-chain verification and external checkpoints; load tests incl. the 3-request ceiling.
5. Backlog: admin screens, persistent login throttle, token revocation/rotation, document-layout printing decision, spooler job tracking, keyboard (arrow) selection highlight in the list.

## 13. Decision log
- 2026-12-14: revised architecture (thin add-on + broker), x86 add-on, SQL Server only.
- 2026-12-15 (s1): consolidated plans into CLAUDE.md; implemented Phase B1 scaffold; kind stays `Unknown` unless mapped.
- 2026-12-15 (s2): hide authors in `HiddenAuthors` (default System); parameter table, default values, description label and Reload Parameters removed; add-on has no Crystal/Template code; Open -> custom per-report form; one session-memory file.
- 2026-12-15 (s3): Phase B2 server-side render; list paging, cached menu index, form shown before data.
- 2026-12-15 (s4): all documentation merged here and the other doc files deleted; picked row highlighted and kept across paging/search; B3 print gate built on application lock + `Requested` reservation before spooling; printing only to allow-listed installed printers, empty list = off; the PDF is kept in broker memory for print resolution; "Completed" = sent to spooler.
- 2026-12-15 (s5): report password chosen by the user (one per user, all reports) replaces the B1 password for sign-in and for the already-printed prompt; B1 password only inside the Report Password form; already-printed documents are rendered locked until the password is entered; `LoginMode` switch kept; no SQL change.

## 14. Session log (append newest last)
### Session 1 - 2026-12-15 - consolidation + Phase B1
Asked: put the plans/PRD/preferences into CLAUDE.md, then execute the next plan. Done: wrote CLAUDE.md, broker Phase B1 (`ReportCatalog`, `AdminService`, `ApiHost`, `02_...sql`, wiring, config keys). Open: admin screens, throttle, revocation, probe never run.

### Session 2 - 2026-12-15 - Report Center UI + viewer shell
Asked: hide Author System; remove parameter/default tables; main table uses whole space; Open -> custom print-layout form; remove Reload Parameters; one session file. Done in `Reports/`: `HiddenAuthors`, maximized sizable form with grid filling it, double-click opens, `ReportViewerForm` shell, `Reports.csproj` x86 and no Crystal refs; deleted `CrystalMetadataService.cs`, `DynamicParameterRenderer.cs`.

### Session 3 - 2026-12-15 - Phase B2 + paging
Asked: proceed to B2, send only changed files, add pagination (or better). Done: broker `CrystalRenderer, TemplateStore, ParameterValidator, ExecutionQueue, PageRasterizer, RenderModels, RenderService`, render/schema/page endpoints in `ApiHost`; add-on `BrokerClient`, parameter-form viewer with page images, paged list (`PageSize`, cached menu index, Freeze, show form first). The cause of the slow first load was walking the B1 menu tree plus per-cell grid writes.

### Session 4 - 2026-12-15 - highlight, documentation cleanup, Phase B3
Asked: highlight the record the user selected; clean up unneeded files and keep one main documentation file; proceed to the next step.
Input found: `B1ReportCenter_v2.zip` was the pre-B2 snapshot and lacked the list/viewer forms; the B2 files arrived in a second flat `files.zip` with colliding names (see section 7). Worked from the second one.
Done: (1) `ReportManagerForm.cs`: `Pick` highlights the row (selection + back colour), `RestorePick` re-applies it after paging, `Reload` keeps the pick if still listed. (2) This file now holds all documentation; list of files to delete in section 7. (3) **B3**: `Docs/03_B1_ReportSecurity_B3.sql`, new `Broker/PrintService.cs`, `RenderService.cs` (keeps PDF, session id, fingerprint; `TakeForPrint`), `ApiHost.cs` (two routes, new constructor argument), `Program.cs` (wiring, B3 self-tests), `App.config` (print keys), add-on `BrokerClient.cs` (`PrintInfo`, `Print`), `ReportViewerForm.cs` (printer combo, reprint password, `LoadPrintInfo`, `PrintNow`). (4) **Fixed a compile error in the delivered B2 `Program.cs`**: `SelfTest()` had no `return`; it now prints ALL PASSED / n FAILED and returns the exit code.
Not compiled or run. Open: everything in section 12; row-highlight API details marked VERIFY; no spooler job tracking.
Next: user sends build errors + probe output; then B4.

### Session 5 - 2026-12-15 - report password flow
Asked: rewrite the logic to the user's flow: when the document number/parameters show the document was already printed, ask a password; it must be the password the USER chose (not the B1 password), set in its own form, one per user for all reports (jomar password123, jesse pass231); signed in as jesse, entering pass231 proceeds to the report. Then continue with the next step.
Input found: `Downloads.zip` held a chat export (it ended right after "I'll read the broker's login code first", nothing delivered) and `B1ReportCenter.zip` (Broker.zip, Reports.zip, CLAUDE.md; no `Docs/`, no Phase0Probe).
Done: (1) Broker `CredentialService` (`SetOwnAsync`, `PolicyError`, `ReportPasswordMinLength`, admin path uses the same rule), `Identity.cs` (`LoginMode`, report-password sign-in, `VerifyB1Async`), `RenderService` (lock after render when already printed, `UnlockAsync`, locked renders serve no page and cannot print), `PrintService` (`PrintStateQuery`, unlocked render skips the second password), `ApiHost` (`/api/report-password/set`, `/unlock`, render answer), `Program.cs` (wiring, 6 self-tests, **fixed the compile error in `B2Tests.Run`**), `App.config`, `Contracts.cs` (`SetOwnAsync`). (2) Add-on `ReportPasswordForm.cs` (new), `ReportViewerForm.cs` (report password sign-in, already-printed gate row), `ReportManagerForm.cs` (button), `BrokerClient.cs` (`Unlock`, `SetReportPassword`, `locked`).
Checked: broker code (minus Crystal/Docnet files) compiled with Mono against stubs, `--selftest` ALL PASSED. Add-on: only `BrokerClient.cs`/`AppSettings.cs` compiled the same way; forms checked by bracket balance only. Nothing ran against B1, SQL, Crystal or a printer.
Decisions: see section 13 (s5). Admin-reset passwords are still possible; a reset password is not forced to change. Reused event names `Assigned`/`Reset` in `RSM.CredentialHistory` and the audit action `ExportPasswordValidated` because the SQL scripts were not available to confirm a CHECK constraint; the reason text says who chose it.
Open: all of section 12 item 1; `usp_PrintState` must return (already printed, credential needed) as in session 4; the password expiry (`CredentialExpiryDays`, 90) now also expires sign-in, the user fixes it in the Report Password form; the report password is also the sign-in secret (trade-off in section 2).
Next: user builds both projects and reports errors, runs Phase0Probe; then B4 protected export.
