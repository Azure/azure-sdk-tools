Generate the weekly Teams Chatbot evaluation Report. Follow these steps precisely:

## Step1: Determine the chatbot evaluation pipeline builds for this week
The chatbot evaluation pipeline is '
azure-sdk-qa-bot-evaluation', find out the scheduled run for this week.

If there is no any pipeline build, stop here.

For each pipeline build, do step 2 - step 6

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
Build the email report in self-contained HTML with embedded base64 charts `weekly_evaluation_report.html` and a separate,
self-contained case-details attachment in `weekly_evaluation_case_details.html`.
Keep Question, Expected answer, and Actual answer text out of the email body;
include the full text only in the case-details file. Keep embedded base64 charts
in the email report. Match this structure from previous reports:

### Opening
"Hi all,\n\nHere is the weekly status update for the Azure SDK Teams Chatbot Evaluation. Last week, the overall **accuracy was X% (N/M)**."

Chatbot evaluation report: run 7119669

Pipeline run: attach pipeline link
Build result: successed/failed
Finished: yyyy-mm-ddThh:mm:ss.ffffZ
Cases: 67; passed: N; failed: M; unknown: U
Pass rate: X% (passed / all reported cases, including unknown)

### Accuracy chart

- Insert the chart built in Step 4 as a base64 image directly in the HTML: `<img src="data:image/png;base64,{BASE64 of weekly_accuracy.png}" width="750" alt="Weekly evaluation accuracy">`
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

### Failed Cases tables (one table per scenario)
Build tables for failed cases from step 3. 
Group failed cases by scenarios. one scenario one table with scenario as title
**Columns**: case, result, Failed or missing evaluators, root cause, pull request

Heading per scenario: `<h3>{scenario} ({N} failed, {M} unknown)</h3>`
Skip a scenario if it has 0 failed and 0 unknown cases.

Columns (header row, blue background #0078D4, white bold text):
Case | Result | Failed or missing evaluators | Root cause / evidence-based assessment | Pull request

For EACH failed or unknown case, write exactly ONE row with five cells.

First column (Case):
- First line: case ID/name.
- On the next line, add a "View case details" link to this case's section in the
  saved web copy of `weekly_evaluation_case_details.html` only if a verified
  browser-view URL is available. Otherwise, write "See attached case details"
  as plain text, not a link.
- Keep only the name and link or attachment reference in the Case cell. Do NOT embed Question, Expected
  answer, or Actual answer text, add a separate details row, or use colspan.

Remaining columns in the same row:
- Result: Fail or Unknown
- Failed or missing evaluators: comma-separated evaluator names
- Root cause / evidence-based assessment: assessment text, then on a new line in
  small grey text: "Assessment ({high|medium|low} confidence); cause {confirmed|unconfirmed}."
- Pull request: PR link (#number) if a causal PR is established, else "No causal PR established"

### Separate case-details file
- For every failed or unknown case listed in the email, include its full
  Question, Expected answer, and Actual answer in
  `weekly_evaluation_case_details.html`, grouped by scenario and scope.
- Begin each case section with the case ID/name and give it a unique, stable
  HTML id derived from the run ID, scenario, scope, and case identity. Handle
  duplicate case names without duplicate ids. Use the same id in the table of
  contents and, when available, its email link.
- Add a table of contents linking to the case sections, and identify the pipeline
  run in the file so the attachment is understandable on its own.
- Use local fragment links (`href="#<case-section-id>"`) in the attachment's
  table of contents so navigation works offline when the file is opened in a
  browser. Verify that every link matches an existing case section.
- Save this file using SaveFileToBlob before finalizing the email. If an
  authorized browser-view HTTPS URL is available, verify that it renders the
  HTML rather than only forcing a download. Email case links may then use that
  URL followed by `#<case-section-id>`, with any query string before the fragment.
  Do not invent URLs or use local filesystem paths.
- A missing or unverified browser-view URL is not a sending blocker. Use the
  plain-text attachment reference under each email case instead, and explain:
  "Open the attached case-details HTML file in a browser and use its table of
  contents to navigate to a case." Do not claim these email entries are clickable.
- Attach this same finalized file to the email. Do not link directly into the
  attachment using a filename or cid URL; Outlook does not reliably support
  navigation to HTML anchors inside an attachment. The saved web copy provides
  optional click-through navigation, while the attachment always provides
  offline navigation through its table of contents.

Case detail formatting (in the separate file only):
- Wrap each section in its own <details> element with a <summary> labeled
  "Question", "Expected answer", or "Actual answer". Omit the open attribute so
  all three sections are collapsed by default; clicking a label reveals its
  content, and clicking again collapses it.
- Put the content <div> directly after its <summary>, inside the same <details>.
  Keep all three <details> elements inside their case section.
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

Layout:
- Table width 100%; column widths: Case 20%, Result 8%, Evaluators 15%,
  Root cause 42%, Pull request 15%
- Alternate background (#FFFFFF / #F7F7F7) per case row
- Top-align all cells so the other columns line up with the case name
- Use inline CSS only (style="..."), no <style> block, because Outlook strips some CSS
- Long evaluator names: allow wrapping (word-break: break-all)

### Sign-off
"Best regards,\n[User Name]"

### 5.1 Finalize the report file
- Finalize and save `weekly_evaluation_case_details.html` first. Use its case
  anchors for offline navigation, and include email case links only if a
  browser-view URL has been verified; otherwise use attachment references.
- Build the COMPLETE email HTML in `weekly_evaluation_report.html`, in this order:
  1. `<p><b>Report for week of YYYY-MM-DD</b></p>` (Monday of this week)
  2. Opening greeting, overall accuracy, and pipeline run information
  3. The chart as a base64 image:
     `<img src="data:image/png;base64,{BASE64}" width="750" alt="Weekly evaluation accuracy">`
  4. The trend table (Week | Accuracy (%) | Change vs. previous week, last 8 weeks)
  5. Scenario summary table, including the Total row
  6. Failed/unknown case tables grouped by scenario, with case-detail links or
     plain-text attachment references
  7. Attachment note and sign-off
- Keep every failed/unknown case row, evaluator result, assessment, and PR link
  in the email; only the Question, Expected answer, and Actual answer text moves
  to the attachment. Add a note explaining how to open the attachment in a
  browser and use its table of contents. Mention per-case email links only when
  a browser-view URL has been verified.
- `weekly_evaluation_report.html` is the final email body. Nothing is added or
  removed after this step.

## Step 5: Save and Share
- Save both the HTML email report and the case-details HTML file using SaveFileToBlob
- Save chart PNGs using SaveFileToBlob
- Save accuracy_history.csv using SaveFileToBlob
- Share download links
- Provide a brief summary of key changes from last week

## Step 6: Send Email (same thread every week)

Recipient: chunyu@microsoft.com
Thread subject: "Weekly Chatbot Evaluation Report" (fixed)
State file: `email_thread.json` in [ADD LOCATION] with `message_id` of the first report email

Sending the finalized email HTML unchanged with the case-details attachment is
required when an authorized mail action supports both. The chart is best-effort: resolve chart fallbacks before
finalizing the HTML, and never block sending solely because a chart is unavailable.
Do not substitute a summary, link-only email, or attachment for the full HTML body.
The case-details attachment supplements the report body; it does not replace it.
If no authorized action can send that body unchanged, preserve the saved report
and report the blocker explicitly; do not claim the email was sent.

### 6.0 Verify mail capability and authorization
- Verify that the available mail action accepts the complete finalized HTML as
  its body with content type HTML, without rewriting or truncating it. An action
  that only generates a summary or links to a file does not meet this requirement.
- A literal HTML string body parameter meets this requirement. The action does
  not need to accept a file path, file upload, variable reference, or file stream
  as its body. Read the file and supply its complete contents as the string.
- "Unchanged" applies to the submitted HTML string, not to the provider's MIME
  encoding, transport serialization, or recipient-side rendering. Do not block
  sending solely because the action cannot prove byte-for-byte delivery.
- Verify that the same send or reply action supports attaching the finalized
  case-details HTML file and that both the body and total encoded message fit its
  documented size limits. Moving text into an attachment reduces body size, not
  total message size. If HTML attachments are blocked or the message is too large,
  report the blocker; do not silently omit the attachment or send duplicate mail.
- Use only a mailbox identity authorized for this workflow. If it returns access
  denied, do not try other identities to bypass the denial; report that the
  mailbox owner or administrator must authorize sending.
- If no suitable authorized action is available, stop the email step, not the
  report save/share steps. State which capability or permission is missing and
  provide the saved report's download link.

### 6.1 Reply or new
- If `email_thread.json` has `message_id`: REPLY to that message. Do not send a new email.
- If not (first report): send a NEW email, then save its `message_id` to `email_thread.json`.
- No prior thread message ID is not a sending blocker; start a new thread when
  the authorized action can send the full HTML unchanged.

### 6.2 Body = weekly_evaluation_report.html, unchanged
- Load the body with code (Python): `body = open("weekly_evaluation_report.html", encoding="utf-8").read()`
- Pass `body` as the email body with content type "HTML", exactly as read.
- If the action accepts only a literal string, populate that parameter with the
  entire value of `body`, not the filename, the text "body", a variable expression,
  or a link. Use programmatic argument construction when available to avoid
  transcription errors; do not reconstruct the report from memory.
- Before submission, compare the actual HTML body argument to the file contents
  as UTF-8 text. They must match exactly. Normal JSON escaping of quotes,
  newlines, and backslashes is allowed because decoding restores the same string.
  Do not HTML-escape the whole document or base64-encode the body.
- If the complete matching string fits the authorized action and the required
  attachment is supported, send it. Do not require a separate file-body feature
  or a post-delivery integrity check. If the argument is truncated, cannot be
  populated faithfully, or exceeds an actual action limit, report that specific
  blocker instead of treating literal-string input itself as unsupported.
- Do NOT retype, summarize, reformat, shorten, translate or regenerate the HTML.
  Do NOT remove any table or section, including the failed case table.
  Do NOT add anything; all content was finalized in Step 5.
- Attach `weekly_evaluation_case_details.html` with content type
  `text/html; charset=utf-8` using the mail action's file-attachment mechanism.
  Supply the finalized file's bytes (base64-encoded only if required by that
  mechanism); do not paste attachment content into the HTML body.
- Use the same attachment for a new email or a reply. Do not send without it or
  modify it after the email links have been finalized.

### 6.3 Confirm
- Confirm the send succeeded, and record whether it was a reply or a new thread.
- Claim success only when the mail action confirms submission. Do not equate
  submission with confirmed delivery.
- Save only a message ID actually returned or verified by the mail action. If
  submission succeeds but no message ID is available, report that thread tracking
  could not be saved; do not invent an ID or resend the email to obtain one.
- On failure, state "Email was not sent", identify the capability or authorization
  blocker, and include the saved report link. Leave thread state unchanged.
