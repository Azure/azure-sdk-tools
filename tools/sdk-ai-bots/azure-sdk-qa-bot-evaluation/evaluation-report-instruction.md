Generate the weekly Teams Chatbot evaluation Report. Follow these steps precisely:

## Step1: Find scheduled chatbot evaluation pipeline builds in the past 24 hours
Find builds of `azure-sdk-qa-bot-evaluation` triggered by the scheduler in the
past 24 hours. Include only scheduled runs (`Build.Reason = Schedule`), not
manual or other trigger types.

If no matching scheduled builds exist, stop here.

For each matching scheduled build, perform Steps 2-7.

## Step 2: Collect the evaluation result from the pipeline artifact and the logs

- Download each `evaluation-results-<scenario>-<scope>` artifact from that run. For each artifact, find the `<scenario>-result-*.json` file. Ignore `*-failed-cases-*.json`; it is not the complete case list.
- Read the result JSON: each entry except the last is a test case; the final entry contains the summary. Determine each case’s status from its evaluator `*_result` fields:
   - **Fail** if any evaluator failed.
   - **Pass** if all applicable evaluator results passed.
   - **Unknown** if a required evaluator result is missing. Missing `groundedness` or `route_channel` results may be omitted.
- For each scenario, count passed, failed, and unknown cases. Calculate pass rate as `passed / all reported cases × 100`. Calculate the overall rate from all available scenario cases. Mark scenarios without a result artifact as unavailable; don’t count them as passing.

## Step 3: Analyze the failed cases
Analyze the failed case root cause, the recent Pull requests which are related with this failure

## Step 4: Generate evaluation accuracy Chart (Python via RunInTerminal)

Build a line chart from scheduled evaluation build history, including the current
build being reported. Complete the history update and verification before
generating the chart, report HTML, or email.

### 4.1 Load accuracy history
- History file: `accuracy_history.csv`, carried forward from the previous task
  run's saved history. Resolve its saved location and download it if necessary;
  do not assume a missing local copy means no history exists.
  - Columns: `run_date` (YYYY-MM-DD, build queue date in UTC), `run_id`,
    `accuracy` (0–100, one decimal). Preserve any existing additional columns.
- Load all existing rows, not just runs from the past 24 hours. Step 1's time
  window selects builds to report, not historical rows to retain.
- If an existing history file cannot be retrieved or parsed, report the error;
  do not silently replace it with an empty history.
- If it does not exist but a previous report exists, rebuild the history from the
  previous report's accuracy table (not from the chart image), then save the file.
- If neither exists, start a new history and add the current build in Step 4.2.

### 4.2 Add and verify the current build's result
- Use the current build's actual run ID and the passed, failed, and unknown
  totals collected in Step 2. Accuracy =
  `Passed / (Passed + Failed + Unknown) × 100`, rounded to one decimal.
  If the denominator is zero, report that accuracy cannot be calculated; do not
  invent a zero-percent or previous-build value.
- Upsert by `run_id`: replace that build's row if it already exists; otherwise
  append it. Never deduplicate by `run_date`, because multiple scheduled builds
  can occur on the same day. Preserve rows for all other builds.
- Sort by `run_date` ascending, using numeric `run_id` ascending to break date
  ties, and write the updated `accuracy_history.csv`.
- Reload the saved CSV and verify that the current `run_id` occurs exactly once,
  its date and accuracy match the current build, and all other builds remain.
  Stop and correct any mismatch before generating the chart.
- When processing multiple builds, carry this updated history into the next
  build's iteration; do not reload an older snapshot that discards prior updates.

### 4.3 Draw the chart (matplotlib)
- Generate the chart from the reloaded, verified CSV from Step 4.2, not the
  pre-update history, a previous PNG, or a previous report.
- Chart type: line chart with a marker on each point
- Title: "Evaluation Accuracy"
- x-axis: date (format `YYYY-MM-DD`, rotate labels 45° if crowded)
- y-axis: accuracy percentage (range 0–100, label "Accuracy (%)")
- Plot one distinct point per build. Use ordered build positions with date
  labels; include the run ID in labels when dates repeat so same-day builds
  do not overlap at the same x position.
- Label each point with its value (e.g. "92.5%"); highlight the current build's
  point in a different color, even when it is not the newest historical build.
- If more than 26 builds, show the most recent 26. If the current build is
  outside that range, show it plus the most recent 25 other builds, in sorted
  order. Keep the complete history in the CSV.
- If only one point exists, still draw it as a single marker with its label
- **Size**: `figsize=(10, 5)` inches, saved at `dpi=150` (≈1500 × 750 px)
- Call `plt.tight_layout()` before saving so labels are not cut off
- Save with `plt.savefig("weekly_accuracy.png", dpi=150, bbox_inches="tight")`
- Before saving, verify that the plotted run IDs include the current build
  exactly once and that its y-value matches its saved CSV accuracy. Regenerate
  the PNG on every report run, even when a PNG already exists.
- Generate the report's trend table from the same updated history and include
  the current build. Use this newly generated PNG for both the report's
  base64 image and the email's CID attachment; do not reuse an older image.

## Step 5: Build HTML Report
Build the email report in self-contained HTML `weekly_evaluation_report.html`
with a base64-embedded chart and a separate,
self-contained case-details attachment in `weekly_evaluation_failed_case_details.html`.
Keep the failed/unknown case table, assessments, Question, Expected answer, and
Actual answer text out of the email body; include them only in the case-details
file. The report's "Failed Cases" section directs readers to that attachment.
The chart must appear in the email above the trend table and scenario summary.
Embed the chart directly in the saved HTML using the data URI below, and preserve
the saved file. When creating the email, replace only that chart's source with a
CID reference and attach the same PNG inline as described in Step 7.
Match this structure from previous reports:

**Prepare the delivery path before finalizing HTML**
- Inspect the authorized mail action's body, content-type, inline-attachment,
  content-ID, file-attachment, and reply
  parameters before generating the final email. Distinguish tool-argument limits
  from the mailbox's total message-size limit; they are not interchangeable.
- Prefer an available, authorized sending integration that reads the saved files
  and constructs the mail request programmatically. A literal HTML parameter can
  accept a programmatically constructed string; it does not require the model
  to reproduce the file through a preview. Do not assume the integration is
  callable from code unless that invocation path is actually available.
- Build a compact email document, not a browser page dump: no HTML comments,
  pretty-printing, duplicate hidden content, or unnecessary wrappers. Use inline
  CSS on parent tables/rows where inherited properties suffice, rather than
  repeating long style attributes on every cell. Preserve the required layout.
- Retain every scenario summary row in the email. Preserve every failed/unknown
  case row, evaluator result, full assessment, confidence statement, PR link,
  and case-detail text in the attachment; do not truncate them to reduce size.
- Read `weekly_accuracy.png` as bytes, base64-encode them, and embed the complete
  encoded value in the saved report's image `src`. Prepare the same PNG as a
  CID inline attachment for the email. Do not omit the chart or substitute a
  trend table, download link, or ordinary non-inline attachment.
- Save the complete compact HTML as `weekly_evaluation_report.html`, then read
  that file as UTF-8 text to derive the email body. Replace only the chart's
  data-URI source with its CID source before submitting the complete resulting
  HTML. For a literal-only action, populate its body argument with that complete
  derived HTML, not a truncated preview.
- When resuming with an existing oversized report, rerun this preparation and
  finalization from the report data before sending. Preserve all report content
  across the email and attachment, moving the failed/unknown case table into
  the attachment. Compact markup and retain the full base64-embedded chart. The
  no-rewriting rule applies after this new finalization, except for the required
  chart-source conversion in Step 7.
- If the complete body still cannot be supplied, use a programmatic file-reading
  sender only when one is available and authorized. Otherwise report the exact
  remaining limitation. Do not invent a mail API, change mailbox identities, or
  claim that preparation guarantees delivery.
- Do not stop solely because the body is read as UTF-8, contains base64, lacks a
  file-reference parameter, or might be truncated. UTF-8 preserves base64 text.
  Distinguish an actual missing transfer path or documented limit from a
  speculative risk. Never knowingly submit only a preview or partial body.

Build self-contained HTML with embedded base64 charts. Match this EXACT structure from previous reports:

### Opening
"Hi all,\n\nHere is the weekly status update for the Azure SDK Teams Chatbot Evaluation. Last week, the overall **accuracy was X% (N/M)**."

Render each opening metadata item on its own line in both the report HTML and
the derived email HTML, except Cases, Passed, Failed, and Unknown, which share
one line. Use explicit `<br>` elements between lines; source-code newlines alone
collapse into spaces in HTML. Populate this template with the current build's values:

```html
<p>
<strong>Chatbot evaluation report:</strong> run {run_id}<br>
<strong>Pipeline run:</strong> <a href="{pipeline_run_url}">{run_id}</a><br>
<strong>Build result:</strong> {actual_build_result}<br>
<strong>Finished:</strong> {finished_timestamp_utc}<br>
<strong>Cases:</strong> {total}; <strong>Passed:</strong> {passed}; <strong>Failed:</strong> {failed}; <strong>Unknown:</strong> {unknown}<br>
<strong>Pass rate:</strong> {accuracy}% (passed / all reported cases, including unknown)
</p>
```

### Accuracy chart

- Add the heading `<h2>Accuracy chart</h2>` and the image:
  `<img id="weekly-accuracy-chart" src="data:image/png;base64,{BASE64 of weekly_accuracy.png}" width="750" alt="Weekly evaluation accuracy" style="display:block;max-width:100%;height:auto;">`.
- Replace the placeholder with the complete base64-encoded PNG bytes generated
  in Step 4, without truncation or ellipses. Do not base64-encode the whole HTML
  document. Keep the image data URI in the saved report HTML; the email uses a
  CID reference to the same image instead.
- Always add an HTML trend table directly below the image: Week | Accuracy (%) |
  Change vs. previous week, last 8 weeks. This supplements, not replaces, the chart.
- Verify the PNG is nonempty and readable, and the saved report's image data URI
  decodes to the generated PNG. Verify the chart renders in the saved HTML.
- If chart generation or decoding fails, correct it and regenerate the report
  before sending. A heading, alt text, or trend table alone does not count as
  a displayed chart.
- If the authorized mail action cannot submit the complete derived HTML, inline
  chart, and case-details attachment together, preserve the files and report that
  specific blocker. Do not silently send a chartless report.

### Scenario summary table

Build an overall table of pass/fail counts and pass rate per scenario.

**Columns**: Scenario | Scope | Passed | Failed | Unknown | Pass rate

**Size & layout**:
- Table width: 100% of the page (max 900px)
- Column widths: Scenario 30%, Scope 20%, Passed 10%, Failed 10%, Unknown 10%, Pass rate 20%
- Font size: 12px; row height: ~24px (padding 4px 8px)
- Rows: one per scenario, sorted by Pass rate ascending; add a final **Total** row in bold
- Alignment: text columns left-aligned, number columns right-aligned
- Pass rate format: one decimal with % (e.g. 92.5%), = Passed / (Passed + Failed + Unknown)

### Failed Cases section (email report only)
- Add the heading `<h3>Failed Cases</h3>`.
- State: "See the attached <strong>weekly_evaluation_failed_case_details.html</strong> for all failed
  and unknown cases, evaluator results, root-cause assessments, and full case
  details. Open the HTML attachment in a browser and use its table of contents
  to navigate to a case."
- Render the filename in bold using the HTML `<strong>` element, not Markdown
  bold markers or escaped HTML tags.
- Do not include individual case rows, assessments, or disclosure controls in
  the email report. Keep the scenario summary and overall counts in the email.
- If there are no failed or unknown cases, state that explicitly in this section.

### Separate case-details file: one table per scenario
- Save all failed and unknown cases from every scenario and scope in the
  self-contained `weekly_evaluation_failed_case_details.html` attachment.
- Group cases by scenario and build one table per scenario, sorted by scenario
  name. Within each table, sort rows by scope and case identity.
- Add the heading `<h3>{scenario} ({N} failed, {M} unknown)</h3>` above each
  table. Skip scenarios with no failed or unknown cases.
- Keep the same four-column format, disclosure controls, and styles below
  for every scenario table.
- Use exactly these four columns, with a blue (#0078D4) header and white bold text:
  Case | Failed or missing evaluators | Root cause / evidence-based assessment | Pull request
- For each failed or unknown case, write exactly one row with four cells:
  - Case: case ID/name, scenario, scope, and Fail/Unknown status, followed by
    the three collapsed Question, Expected answer, and Actual answer sections
    described below. Keep their full text inside this cell.
  - Failed or missing evaluators: comma-separated evaluator names.
  - Root cause / evidence-based assessment: the full assessment, reasoning,
    supporting evidence, and references. Then on a new line in small yellow
    text: "Assessment ({high|medium|low} confidence); cause {confirmed|unconfirmed}."
  - Pull request: PR link (#number) if a causal PR is established, else "N/A".
- Give each case row a unique, stable
  HTML id derived from the run ID, scenario, scope, and case identity. Handle
  duplicate case names without duplicate ids. Use the same id in the table of
  contents.
- Add a table of contents linking to the case rows, and identify the pipeline
  run in the file so the attachment is understandable on its own.
- Use local fragment links (`href="#<case-section-id>"`) in the attachment's
  table of contents so navigation works offline when the file is opened in a
  browser. Verify that every link matches an existing case row.
- Save this file using SaveFileToBlob before finalizing the email and attach the
  same finalized file. A missing or unverified browser-view URL is not a sending
  blocker; the report directs readers to the attachment.
- Do not link directly into the
  attachment using a filename or cid URL; Outlook does not reliably support
  navigation to HTML anchors inside an attachment. The attachment provides
  offline navigation through its table of contents.
- If there are no failed or unknown cases in any scenario, add a notice that
  there are no failed or unknown cases; do not create empty scenario tables.

Case detail formatting (in the separate file only):
- Wrap each section in its own <details> element with a <summary> labeled
  "Question", "Expected answer", or "Actual answer". Omit the open attribute so
  all three sections are collapsed by default; clicking a label reveals its
  content, and clicking again collapses it.
- Put the content <div> directly after its <summary>, inside the same <details>.
  Keep all three <details> elements inside the row's Case cell.
- Use native HTML disclosure controls only; do not use JavaScript.
- The interactive layout is intended for a browser, including when opening the
  saved attachment. Do not rely on Outlook's attachment preview supporting
  collapsible controls or scrollbars.
- Put each block's text in a <div> with a light grey background (#F5F5F5),
  padding 6px, font-size 12px, white-space: pre-wrap (to keep line breaks).
  In the interactive HTML report, give each content <div> a fixed height of
  160px with box-sizing: border-box, overflow-y: auto, and overflow-wrap: anywhere.
  When expanded, long content scrolls vertically within its section instead of
  increasing the row height. Apply this height to the content <div>, not the
  <details> or <summary>, so collapsed sections occupy only their label height.
- HTML-escape the text (& < > ") so code samples and tags show as text and
  do not break the email layout.
- Keep the full text in the separate file; do not truncate scrollable content.
- If a value is missing, write "Not available". Never leave it blank or skip the block.

Attachment table layout:
- Table width 100%; column widths: Case 30%, Evaluators 15%,
  Root cause 40%, Pull request 15%
- Alternate background (#FFFFFF / #F7F7F7) per case row
- Top-align all cells so the other columns line up with the case name
- Use inline CSS only (style="..."), no <style> block, because Outlook strips some CSS
- Long evaluator names: allow wrapping (word-break: break-all)

### Sign-off
"Best regards,\n[User Name]"

### 5.1 Finalize the report file
- Finalize and save `weekly_evaluation_failed_case_details.html` first, with
  one table per scenario and case-row anchors for offline navigation.
- Build the COMPLETE email HTML in `weekly_evaluation_report.html`, in this order:
  1. `<p><b>Evaluation Report for YYYY-MM-DD</b></p>`
  2. Opening greeting, overall accuracy, and pipeline run information
  3. "Weekly accuracy chart" heading and the required base64-embedded image:
     `<img id="weekly-accuracy-chart" src="data:image/png;base64,{BASE64 of weekly_accuracy.png}" width="750" alt="Weekly evaluation accuracy" style="display:block;max-width:100%;height:auto;">`
  4. The trend table (Week | Accuracy (%) | Change vs. previous week, last 8 weeks)
  5. Scenario summary table, including the Total row
  6. "Failed Cases" heading and a notice directing readers to the attached HTML,
     without individual case rows
  7. Attachment note and sign-off
- Keep every failed/unknown case row, evaluator result, full assessment,
  confidence statement, PR link, Question, Expected answer, and Actual answer
  in the attachment, not the email. In the report's "Failed Cases" section,
  explain how to open the attachment in a browser and use its table of contents.
- `weekly_evaluation_report.html` is the finalized source for the email body.
  Do not modify this saved file. The only permitted change in the derived email
  HTML is replacing the chart's data-URI source with its CID source in Step 7.
- Record its UTF-8 byte size and confirm the complete intended body is available
  to the chosen sending path before marking finalization complete. This is not
  an exact-match verification requirement.
- The saved report HTML is self-contained for the chart; opening it in a browser
  must not require a separate image file or MIME attachment.

## Step 6: Save and Share
- Save both the HTML email report `weekly_evaluation_report.html` and the case-details HTML file `weekly_evaluation_failed_case_details.html` using SaveFileToBlob
- Save chart PNGs using SaveFileToBlob
- Save the updated and verified `accuracy_history.csv` from Step 4.2 using
  SaveFileToBlob to the resolved history location for future task runs. Confirm
  the saved version contains the current build's row and retain its location
  for the next run. Report a failed save explicitly; a local-only update is not
  a successful history publication.
- Share download links
- Provide a brief summary of key changes from last week

## Step 7: Send Email (same thread every week)

Recipient: azuresdkqabotproject@service.microsoft.com
Thread subject: "Weekly Chatbot Evaluation Report" (fixed)
State file: `email_thread.json` in [ADD LOCATION] with `message_id` of the first report email

Sending the complete derived email HTML with a CID inline accuracy chart and
the case-details attachment is required when an authorized mail action supports
all three. The chart is required; do not replace it with a trend-table-only email.
Do not substitute a summary, link-only email, or attachment for the full HTML body.
The case-details attachment supplements the report body; it does not replace it.
Exact-match verification is not a prerequisite for sending the full literal HTML.
If no authorized action can submit the full body, inline chart, and case-details attachment, preserve the saved report
and report the blocker explicitly; do not claim the email was sent.

### 7.1 Reply or new
- If `email_thread.json` has `message_id`: REPLY to that message. Do not send a new email.
- If not (first report): send a NEW email, then save its `message_id` to `email_thread.json`.
- No prior thread message ID is not a sending blocker; start a new thread when
  the authorized action can send the full HTML, inline chart, and case-details attachment.

### 7.2 Derive the email body and attach the chart inline
- Read the finalized `weekly_evaluation_report.html` as UTF-8 text using the
  available file-reading integration.
- Locate exactly one `<img>` with `id="weekly-accuracy-chart"`. Verify its
  data URI decodes to the generated `weekly_accuracy.png`. If the chart is
  missing, duplicated, or mismatched, correct the report before sending.
- In an in-memory copy, replace only that image's `src` value with
  `cid:weekly-accuracy-{run_id}`, using the actual run ID. Preserve all other
  report text, tables, links, image attributes, and styles. Leave the saved
  base64-embedded report unchanged.
- Pass the complete derived HTML as the actual email body value with content
  type HTML, not plain text. This approved chart-source conversion is not
  shortening or substituting the report.
- Construct the request using the sending integration's documented schema and
  normal JSON serialization. Do not pass a filename or expression as the body,
  HTML-escape the whole document, or base64-encode the whole HTML body.
- Attach `weekly_accuracy.png` as `image/png`, marked inline, with content ID
  `weekly-accuracy-{run_id}` exactly matching the HTML CID reference. For
  Microsoft Graph, use a `fileAttachment` with
  `@odata.type: "#microsoft.graph.fileAttachment"`, `name: "weekly_accuracy.png"`,
  `contentType: "image/png"`, `isInline: true`, the matching `contentId`, and
  `contentBytes` containing the base64-encoded PNG bytes. For another action,
  use its documented equivalent. Ordinary attachment support alone does not
  establish inline-image support.
- Include the inline PNG for both new emails and replies; do not rely on a
  chart attachment from an earlier message. Do not substitute a hosted URL.
- Attach `weekly_evaluation_failed_case_details.html` with content type
  `text/html; charset=utf-8` using the mail action's file-attachment mechanism.
- Before submission, check that the intended HTML contains the chart's CID
  reference, its matching inline PNG is included, and the finalized case-details
  file is included as a separate, non-inline attachment.
  A programmatic source/body comparison is useful when available but optional;
  lack of comparison tooling is not a sending blocker.
- Invoke the authorized send/reply action once when the complete payload is
  available and no known limit or authorization failure blocks it. Preparation,
  a saved file, or a described request is not a send attempt.
- If the action explicitly rejects the request before accepting it, correct the
  reported schema, content-type, or payload issue and retry when safe. Do not
  retry blindly after a timeout or ambiguous result; check submission status
  through the authorized integration first to avoid duplicate emails.

### 7.3 Confirm
- Record the mail action's actual submission result and whether it was a reply
  or a new thread. Save a thread message ID only when returned or independently
  verified; never invent one or resend merely to obtain one.
- When authorized access to the received message is available, inspect it in
  the recipient's email client. Confirm that the chart image, not merely its
  heading or alt text, is visible above the trend table and scenario summary,
  and that the case-details attachment is present.
- Browser rendering of the saved HTML and successful submission do not prove
  received-email rendering. CID inline images improve email-client compatibility
  but do not guarantee rendering. If the chart is missing, inspect the submitted
  CID reference, matching content ID, inline flag, and PNG content when authorized
  evidence is available. Do not repeatedly resend identical messages.
- Report submission and chart display separately:
  - "Email submitted; chart display verified" only after both confirmations.
  - "Email submitted; chart display not verified" when the action accepted the
    message but received-client inspection is unavailable.
  - "Email submitted; chart not displayed" when received-client inspection
    confirms the image is missing or blocked. Explain the observed limitation.
  - "Email was not sent" only when no attempt was made or submission was
    explicitly rejected; include the concrete blocker and saved report link.
  - "Submission status unknown" after an ambiguous result that cannot be
    resolved. Do not claim either success or confirmed failure.
- Leave thread state unchanged on rejected or unattempted sends. A chart-display
  failure after accepted submission is not a send failure; retain any verified
  thread ID and do not send a duplicate.
