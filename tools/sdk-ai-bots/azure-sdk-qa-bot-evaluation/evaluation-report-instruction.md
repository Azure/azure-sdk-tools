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
Analyze the failed case root cause, the recent Pull request which is related with this failure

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
- If this week's run failed or produced no result, do not add a row;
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
Build self-contained HTML with embedded base64 charts. Match this EXACT structure from previous reports:

### Opening
"Hi all,\n\nHere is the weekly status update for the Azure SDK Teams Chatbot Evaluation. Last week, the overall **accuracy was X% (N/M)**."

Chatbot evaluation report: run 7119669

Pipeline run: attach pipeline link
Build result: successed/failed
Finished: yyyy-mm-ddThh:mm:ss.ffffZ
Cases: 67; passed: N; failed: M; unknown: U
Pass rate: X% (passed / all reported cases, including unknown)

Build an overall table of pass/fail counts and pass rate per scenario.

**Columns**: Scenario | Scope | Passed | Failed | Unknown | Pass rate

**Size & layout**:
- Table width: 100% of the page (max 900px)
- Column widths: Scenario 30%, Scope 20%, Passed 10%, Failed 10%, Unknown 10%, Pass rate 20%
- Font size: 12px; row height: ~24px (padding 4px 8px)
- Rows: one per scenario, sorted by Pass rate ascending; add a final **Total** row in bold
- Alignment: text columns left-aligned, number columns right-aligned
- Pass rate format: one decimal with % (e.g. 92.5%), = Passed / (Passed + Failed + Unknown)

### Accuracy chart

- Insert the chart  built in Step 4 as a base64 image directly in the HTML: `<img src="data:image/png;base64,{BASE64 of weekly_accuracy.png}" width="750" alt="Weekly evaluation accuracy">`
- Always add an HTML trend table directly below it (so the data shows even if the image is blocked):  Week | Accuracy (%) | Change vs. previous week, last 8 weeks.
- If the base64 image cannot be added for any reason, send with the trend table only and add the line: "Chart image not included this week."

### Failed Cases (if any)
Build tables for failed cases from step 3. 
Group failed cases by scenarios. one scenario one table with scenario as title
**Columns**: case, result, Failed or missing evaluators, root cause, pull request

**Size & layout**:
- Table width: 100% of the page (max 900px)
- Column widths: case 20%, result 20%, Failed or missing evaluators 10%, root cause 40%, pull request 10%
- Font size: 12px; row height: ~24px (padding 4px 8px)
- Rows: one per case; add a final **Total** row in bold
- Alignment: text columns left-aligned, number columns right-aligned

### Sign-off
"Best regards,\n[User Name]"

### 5.1 Finalize the report file
- Build the COMPLETE email HTML in `weekly_evaluation_report.html`, in this order:
  1. `<p><b>Report for week of YYYY-MM-DD</b></p>` (Monday of this week)
  2. All report sections (summary table, failed case table, all other tables)
  3. The chart as a base64 image:
     `<img src="data:image/png;base64,{BASE64}" width="750" alt="Weekly evaluation accuracy">`
  4. The trend table (Week | Accuracy (%) | Change vs. previous week, last 8 weeks)
- `report.html` is the final email body. Nothing is added or removed after this step.

## Step 5: Save and Share
- Save the HTML report using SaveFileToBlob
- Save chart PNGs using SaveFileToBlob
- Save accuracy_history.csv using SaveFileToBlob
- Share download links
- Provide a brief summary of key changes from last week

## Step 6: Send Email (same thread every week)

Recipient: chunyu@microsoft.com
Thread subject: "Weekly Chatbot Evaluation Report" (fixed)
State file: `email_thread.json` in [ADD LOCATION] with `message_id` of the first report email

SENDING IS MANDATORY. The chart is best-effort. Never skip, delay or stop sending
because of how the chart is displayed. If a chart method fails, use the next one and send.

### 6.1 Reply or new
- If `email_thread.json` has `message_id`: REPLY to that message. Do not send a new email.
- If not (first report): send a NEW email, then save its `message_id` to `email_thread.json`.

### 6.2 Body = report.html, byte-for-byte
- Load the body with code (Python): `body = open("weekly_evaluation_report.html", encoding="utf-8").read()`
- Pass `body` as the email body with content type "HTML", exactly as read.
- Do NOT retype, summarize, reformat, shorten, translate or regenerate the HTML.
  Do NOT remove any table or section, including the failed case table.
  Do NOT add anything; all content was finalized in Step 5.
- No attachments of any kind.

### 6.3 Confirm
- Confirm the send succeeded, and record whether it was a reply or a new thread.

