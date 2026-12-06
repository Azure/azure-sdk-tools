Generate the weekly Teams Chatbot evaluation Report. Follow these steps precisely:

## Step1: Determine the chatbot evaluation pipeline builds for this week
The chatbot evaluation pipeline is '
azure-sdk-qa-bot-evaluation', find out the scheduled run for this week.

If there is no any pipeline build, stop here.

For each pipeline build, do step 2 - step 7

## Step 2: Collect the evaluation result from the pipeline artifact and the logs

- Download each `evaluation-results-<scenario>-<scope>` artifact from that run. For each artifact, find the `<scenario>-result-*.json` file. Ignore `*-failed-cases-*.json`; it is not the complete case list.
- Read the result JSON: each entry except the last is a test case; the final entry contains the summary. Determine each case’s status from its evaluator `*_result` fields:
   - **Fail** if any evaluator failed.
   - **Pass** if all applicable evaluator results passed.
   - **Unknown** if a required evaluator result is missing. Missing `groundedness` or `route_channel` results may be omitted.
- For each scenario, count passed, failed, and unknown cases. Calculate pass rate as `passed / all reported cases × 100`. Calculate the overall rate from all available scenario cases. Mark scenarios without a result artifact as unavailable; don’t count them as passing.

## Step 3: Analyze the failed cases
Analyze the failed case root cause, the recent Pull requests which are related with this failure

## Step 4: Generate weekly evaluation accuracy Chart (Python via RunInTerminal)

Build a line chart of weekly evaluation accuracy across all scheduled evaluation pipeline runs.

### 4.1 Load accuracy history
- History file: `accuracy_history.csv` in previous task run.
  - Columns: `week_start` (YYYY-MM-DD, Monday of the run's week), `run_date` (YYYY-MM-DD), `run_id`, `accuracy` (0–100, one decimal)
- If the history file exists, load it.
- If it does not exist but a previous report exists, rebuild the history from the
  previous report's accuracy table (not from the chart image), then save the file.
- If neither exists, this is the first report: start a new history with this week's run only.

### 4.2 Add this week's result
- Accuracy = [DEFINE, e.g. Passed / (Passed + Failed + Unknown) × 100], rounded to one decimal.
- Use all the scheduled pipelines run for this week; ignore manual or ad-hoc runs.
- If a row for the same `week_start` and `run_date` already exists, replace it (no duplicates).
- Sort by `run_date` ascending and save the updated history file.

### 4.3 Draw the chart (matplotlib)
- Chart type: line chart with a marker on each point
- Title: "Weekly Evaluation Accuracy"
- x-axis: date (format `YYYY-MM-DD`, rotate labels 45° if crowded)
- y-axis: accuracy percentage (range 0–100, label "Accuracy (%)")
- Label each point with its value (e.g. "92.5%"); highlight the latest point in a different color
- If more than 26 weeks, show only the most recent 26
- If only one point exists, still draw it as a single marker with its label
- **Size**: `figsize=(10, 5)` inches, saved at `dpi=150` (≈1500 × 750 px)
- Call `plt.tight_layout()` before saving so labels are not cut off
- Save with `plt.savefig("weekly_accuracy.png", dpi=150, bbox_inches="tight")`

## Step 5: Build HTML Report
Build the email report in self-contained HTML `weekly_evaluation_report.html` and a separate,
self-contained case-details attachment in `weekly_evaluation_failed_case_details.html`.
Keep the failed/unknown case table, assessments, Question, Expected answer, and
Actual answer text out of the email body; include them only in the case-details
file. The report's "Failed Cases" section directs readers to that attachment.
Embed the chart only when
the chosen mail action can accept its full literal HTML body; otherwise use the
chart fallback below. Match this structure from previous reports:

### Prepare the delivery path before finalizing HTML
- Inspect the authorized mail action's body, content-type, attachment, and reply
  parameters before generating the final email. Distinguish tool-argument limits
  from the mailbox's total message-size limit; they are not interchangeable.
- Build a compact email document, not a browser page dump: no HTML comments,
  pretty-printing, duplicate hidden content, or unnecessary wrappers. Use inline
  CSS on parent tables/rows where inherited properties suffice, rather than
  repeating long style attributes on every cell. Preserve the required layout.
- Retain every scenario summary row in the email. Preserve every failed/unknown
  case row, evaluator result, full assessment, confidence statement, PR link,
  and case-detail text in the attachment; do not truncate them to reduce size.
- If an embedded base64 chart would make the full literal body impractical to
  construct or exceed a documented action limit, omit the image before
  finalization, keep the trend table, and add "Chart image not included this week."
  Save the chart PNG separately. Do not transfer a large base64 image through the
  model merely to reproduce an already saved image.
- For a literal-only action, construct the complete compact HTML as the intended
  body argument first, then save that same content as `weekly_evaluation_report.html`.
  Do not finalize a large file first and make successful sending depend on
  copying its entire source back through a truncated file preview.
- When resuming with an existing oversized report, rerun this preparation and
  finalization from the report data before sending. Preserve all report content
  across the email and attachment, moving the failed/unknown case table into
  the attachment. Compact markup and apply the optional-chart fallback. The
  no-rewriting rule applies after this new finalization, not to this preparation.
- If the complete body still cannot be supplied, use a programmatic file-reading
  sender only when one is available and authorized. Otherwise report the exact
  remaining limitation. Do not invent a mail API, change mailbox identities, or
  claim that preparation guarantees delivery.

### Opening
"Hi all,\n\nHere is the weekly status update for the Azure SDK Teams Chatbot Evaluation. Last week, the overall **accuracy was X% (N/M)**."

Chatbot evaluation report: run 7119669

Pipeline run: attach pipeline link
Build result: successed/failed
Finished: yyyy-mm-ddThh:mm:ss.ffffZ
Cases: 67; passed: N; failed: M; unknown: U
Pass rate: X% (passed / all reported cases, including unknown)

### Accuracy chart

- When the delivery path supports it, insert the chart built in Step 4 as a base64 image directly in the HTML: `<img src="data:image/png;base64,{BASE64 of weekly_accuracy.png}" width="750" alt="Weekly evaluation accuracy">`
- Always add an HTML trend table directly below it (so the data shows even if the image is blocked): Week | Accuracy (%) | Change vs. previous week, last 8 weeks.
- If the base64 image cannot be added for any reason, send with the trend table only and add the line: "Chart image not included this week."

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
- State: "See the attached weekly_evaluation_failed_case_details.html for all failed
  and unknown cases, evaluator results, root-cause assessments, and full case
  details. Open the HTML attachment in a browser and use its table of contents
  to navigate to a case."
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
  1. `<p><b>Report for week of YYYY-MM-DD</b></p>` (Monday of this week)
  2. Opening greeting, overall accuracy, and pipeline run information
  3. The chart as a base64 image when supported by the prepared delivery path:
     `<img src="data:image/png;base64,{BASE64}" width="750" alt="Weekly evaluation accuracy">`
     Otherwise, the chart-fallback notice.
  4. The trend table (Week | Accuracy (%) | Change vs. previous week, last 8 weeks)
  5. Scenario summary table, including the Total row
  6. "Failed Cases" heading and a notice directing readers to the attached HTML,
     without individual case rows
  7. Attachment note and sign-off
- Keep every failed/unknown case row, evaluator result, full assessment,
  confidence statement, PR link, Question, Expected answer, and Actual answer
  in the attachment, not the email. In the report's "Failed Cases" section,
  explain how to open the attachment in a browser and use its table of contents.
- `weekly_evaluation_report.html` is the final email body. Nothing is added or
  removed after this step.
- Record its UTF-8 byte size and confirm the complete intended body is available
  to the chosen sending path before marking finalization complete. This is not
  an exact-match verification requirement.

## Step 6: Save and Share
- Save both the HTML email report `weekly_evaluation_report.html` and the case-details HTML file `weekly_evaluation_failed_case_details.html` using SaveFileToBlob
- Save chart PNGs using SaveFileToBlob
- Save accuracy_history.csv using SaveFileToBlob
- Share download links
- Provide a brief summary of key changes from last week

## Step 7: Send Email (same thread every week)

Recipient: chunyu@microsoft.com
Thread subject: "Weekly Chatbot Evaluation Report" (fixed)
State file: `email_thread.json` in [ADD LOCATION] with `message_id` of the first report email

Sending the full finalized email HTML with the case-details attachment is
required when an authorized mail action supports both. The chart is best-effort: resolve chart fallbacks before
finalizing the HTML, and never block sending solely because a chart is unavailable.
Do not substitute a summary, link-only email, or attachment for the full HTML body.
The case-details attachment supplements the report body; it does not replace it.
Exact-match verification is not a prerequisite for sending the full literal HTML.
If no authorized action can submit the full body and attachment, preserve the saved report
and report the blocker explicitly; do not claim the email was sent.

### 7.1 Reply or new
- If `email_thread.json` has `message_id`: REPLY to that message. Do not send a new email.
- If not (first report): send a NEW email, then save its `message_id` to `email_thread.json`.
- No prior thread message ID is not a sending blocker; start a new thread when
  the authorized action can send the full HTML and required attachment.

### 7.2 Body = report.html, byte-for-byte
- Load the body with code (Python): `body = open("weekly_evaluation_report.html", encoding="utf-8").read()`
- Pass `body` as the email body with content type "HTML", exactly as read.
- Attach `weekly_evaluation_failed_case_details.html` with content type
  `text/html; charset=utf-8` using the mail action's file-attachment mechanism.

### 7.3 Confirm
- Confirm the send succeeded, and record whether it was a reply or a new thread.
- Claim success only when the mail action confirms submission. Do not equate
  submission with confirmed delivery.
- On failure, state "Email was not sent", identify the capability or authorization
  blocker, and include the saved report link. Leave thread state unchanged.
