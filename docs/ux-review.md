# Statement Downloader UX review and implementation handoff

The compact Accounts rows, attention counts, and direct PDF actions make the overview easier to scan. The next pass should make editing and feedback predictable across the app. Start with the confirmed loss of unsaved edits, then unify account editing, action feedback, and typography.

## P1 Keep account drafts safe

**Reproduced in the browser.** Open an account from Accounts, choose **Edit account**, change the filename to a valid template, then click **All settings**. Settings opens and the draft disappears without confirmation. Cancel and switching to another editor on the Settings page prompted when the draft was dirty.

The drawer link calls `closeDrawer()` before the navigation handler can inspect the draft. The browser Back/Forward handler also goes directly to render in the reviewed source. Route every way out through one draft guard. Offer **Keep editing** and **Discard changes** when leaving would destroy edits. Keep drafts scoped to their own form so opening an account does not trigger a discard prompt for notification edits that remain on screen.

**Done when:** All settings, other in-app navigation, browser Back/Forward, closing the drawer, Escape, and clicking the backdrop preserve the draft when the user chooses to keep editing. A clean editor closes without a prompt. Canceling returns keyboard focus to the trigger. Validation or a failed save preserves entered values. Account settings and the activity-only schedule choice currently write through separate requests, so handle a partial success accurately if the second write fails.

## P2 Use one account editor from both entry points

**Observed in the browser.** Settings expands the account row in place. The same fields open in a side drawer from account details. The drawer says notification addresses are set “above,” even though that control is on another page. The drawer already has sticky actions and both editors have a destination preview.

Use the same named drawer from Settings and the account page. Keep expanders for read-only sections such as document history. Group the fields under **Organization**, **File destination**, and **Schedule and notifications**. Make the resolved destination visible without hovering, including the machine-specific base folder. Place validation beside the relevant field and keep the editable template and example distinct. Link to notification settings from the help text through the same draft guard. Give Settings direct navigation to **Accounts**, **Storage**, and **Notifications** so users can find the right scope.

**Done when:** Both entry points show the same controls, labels, validation, and keyboard behavior. Save and Cancel remain accessible while scrolling. Saving or canceling from the account list returns to the same filtered context. A valid filename change updates the example and a template with no date token identifies the filename field as the problem.

## P2 Standardize action feedback and repeated clicks

**Reviewed in source.** Saving Notifications shows inline “Saved.” Saving an account in Settings highlights the row, while saving in the drawer closes it. Send test uses a blocking alert. Many actions already disable their button group during the request, while Open PDF calls `window.open` with a new tab on each click. The check action's request state ends after scheduling and a short delay, which is different from the job finishing.

Use a shared pending state and guard each operation by its target and action across repeated clicks or rerenders. Reuse the same PDF tab for a given document. Use accessible toasts for short events such as **Account settings saved**. Keep input errors beside their fields. For checks and other work that continues after the request, show the durable state and last outcome on the account or in activity. A test notification should report per-channel success or failure when the results differ.

**Done when:** A rapid double-click or repeated keyboard activation starts one operation per target and action. Duplicate scheduling is also prevented when the same action can be reached from two controls. Controls recover on failure, users can tell “started” from “finished,” and feedback is announced to assistive technology. Apply the pattern to account and settings saves, Check now, Send test, document opening, and Review actions.

## P2 Establish a shared typography scale

**Observed in the stylesheet.** The body is 15 px, the account drawer title is 16 px, section headings can be 15 px, and form labels and helper text are 13.5 px and 13 px. The global text-input rule uses monospace for ordinary values such as group names and tags.

Keep the system font. Use reusable size, weight, and line-height styles by role. Suggested starting values are **20 px / 600** for page and drawer titles, **16 px / 600** for section titles, **16 px / 400** for body and form values, **14–16 px / 600** for labels and actions, and **13–14 px / 400** for supporting text. Reserve monospace for paths, filename templates, and technical tokens. Use relative units and keep small text legible, especially muted helper text and statuses.

**Done when:** Equivalent roles look the same in Accounts, Settings, Review, Issues, and the drawer. At 200% zoom, users can read labels and errors and reach the drawer actions. Check text contrast on the surfaces where it actually appears. The proposed sizes are design defaults. Use [USWDS typography guidance](https://designsystem.digital.gov/components/typography/) and [WCAG 2.2](https://www.w3.org/TR/WCAG22/) as references.

## Implementation and verification

Start in [the UI source](../src/StatementDownloader.App/ui/index.html), especially `editAccount`, `editInDrawer`, `confirmDiscard`, `saveAccount`, `working`, `run`, `openDoc`, and the navigation handlers. Preserve the compact dashboard, filters, and quick PDF access during the consistency pass.

Browser review covered Accounts, Settings, and account details, including opening both editors, editing a temporary filename, inspecting field validation, and reproducing silent draft loss. Save outcomes and repeated click behavior were inspected in source. During implementation, use disposable configuration and sample documents to exercise saved changes, notification outcomes, review actions, and failure paths. The live review queue was empty during the walkthrough.
