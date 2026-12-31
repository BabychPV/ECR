<!-- audience: admin -->
# A4. Data sources, mapping, PI data, pipeline, dependency graph, report datasets

This section describes the screens that are connected with automatic data collection and with preparing data for external reports. The screens “Sources”, “Mapping”, “Data pipeline” and “PI data” are in the “Interfaces” group, “Report datasets” is in the “Reports” group, and “Dependency graph” is in the “Configure” group; all of them are visible only to the administrator.

Setting the source admission (“Any data” / “Approved only”) and the automatic recalculation switch on the “Dependency graph” screen is described in section A8.1, and what these settings mean for the user is in section 9.

If collection sources are not set up, ECR works normally: data is entered by hand. In that case the screens “Mapping preview”, “Data pipeline” and “PI data” show an empty state with the “Set up sources” button.

## A4.1. Data sources

![Data sources: connections on the left, what is read on the right](img/admin/admin_sources.webp)

The screen shows where the collected values come from: the PI system and SQL databases. Each source works on its own schedule.

On the left are the connections, on the right is one thing at a time: all connections, one connection, one item that is read, or the trash. What is open is kept in the page address, so you can share the link.

**On the left.** “All connections”, then each connection with its transport and the number of items read from it. A number on the right says how many of them need attention: the last read failed, nothing was ever read, or there is a gap. “Sign-in rejected” or “Password not readable” stands under the name when the connection cannot sign in. “New connection” is at the top, “Trash” is at the bottom (deleted connections, items and streams, with “Restore”).

**“All connections” and a connection** have the same tabs:

1. “What is read” — each row is an item: a table, a view, an element or an event template. The columns are “Writes to” (a calculation or a registry), “Schedule”, “Last read”, “Gap” and the button “Read now”. Items with problems stand first. The counters above the list (failed, with a gap, never read, inactive) show only those rows; there is also a search and filters by destination and by schedule.
   - “0 points” in the warning colour means that the source answered and gave nothing: check the item and the period.
   - “since Dec 26” is the moment the reading stopped. “over 45 days” means that the gap is older than ECR looks back, so its real beginning is not known.
   - An item read only by hand has a gap when its last read failed or a period before it was missed; the time since a successful read is no gap. An item whose schedule is switched off has one: nothing is read by itself any more, and “schedule is off” stands under the date.
   - “deletion on hold” means that more events have gone from the source than may be deleted at once: check them and confirm in the “Events” tab of the item.
   - On the page of a connection the switch “State / Setup” shows the setup of the same items: the key attribute, the registry, what to do when an element disappears in PI, and whether the item is active.
2. “Read history” — every read with its state, period and number of points. Filters: connection, what was read, state, “From” and “To”. The state opens the details of the read.
3. “Not applied” — values that were collected but did not reach the cells: the period was closed, a manually entered value was kept, or the field has too many points. Filter: “Reason”.

A connection also has “Schedule”, “Events from PI” (for PI) and “Connection” (its settings). In its “More actions” menu (three dots) are clarifying the kinds of items, finding element identifiers and “Delete connection”.

**The page of an item** opens by its name. It shows where the values go (source → key → calculation or registry → methodology, and the schedule), the tabs “Events”, “Read history”, “Not applied” and “Setup”, and the menu “More actions”.

If the last read failed or there is a gap, the page says why and since when. “Read now” reads the last 7 days; for a view that a calculation reads it starts the read of that calculation. If nothing uses the item yet, there is no button and the page says what to link it to. “Read from <date>” reads everything from the beginning of the gap; for more than 7 days ECR asks first. Such a read goes on in the background, week by week: you can leave the page, and the progress is in “Read history”. An item that writes to a registry is always read whole, so it has no such button.

Connection test. On the connection card, “Test connection” starts the test at once, with no dialog and no reason. The test shows its progress in a notification at the top of the screen, “Test connection: <name>”: first “Waiting for the source to answer…” with a “Cancel” button, then the result — “The source answered” with the number of entities (this notification closes by itself), the reason for the failure, or “The source did not answer within N s. Check the network and try again.” (these notifications close with the cross). While the test runs, the button of this connection is busy and a repeated click sends no new request; you can leave the card — the result still appears. “Cancel” stops the test (“The test was stopped”). The test waits for an answer for no more than 90 seconds (setting `Sources:TestTimeoutSeconds`), even if the link to the PI server broke in the middle of the test, and you can repeat it right after that. Each test is written to the security journal: who, when, which connection, success, and whether the wait ran out. The test button in the form for creating and changing a connection works the same way, without a “Reason” field.

Adding a collection entity (“Add collection entity” on the page of a connection). For PI SQL Client the catalog is a tree: at the root are element templates, views (if configured) and event templates. “Open” on a template shows its elements and the template attributes; “Open” on an element shows its attributes. Every attribute is shown with its owner — “template › element › attribute” — so identical names such as Name_En are no longer confused. What each part of the window does:

- “Chosen” at the top of the window: what will be added — kind, full name with the owner and the path in PI AF. It stays visible while you browse; you do not need to scroll.
- “Up one level”, the path line (“Catalog root › template › element”; any level is clickable) and “Search in this level” (filters the rows of the open level by name).
- The kind badge on each row (hover or focus it for an explanation): element template, template attribute, view, event template, element, attribute. “Choose” is offered for an element (feeds a registry), an attribute of an element (collected into a document column) and an event template (read on the “Events from PI” tab). A template attribute and a view are marked “reference only”: collection by template and from views is configured separately (decision D-597).
- “Who is the master of the data”: External, Hybrid or Local — for a registry fed from the entity (who keeps the entries; see the hint ⓘ).
- After “Add collection entity” a notification says what is next: Schedule (when to collect), Mapping (which column it fills), Registry (if it feeds a registry). An added entity collects nothing until it has a schedule.
- In “What is read”, “Setup”, the columns are “What is read” (kind, name with the owner, path), “Registry it writes to” (one registry per entity in a connection; without it registry fields cannot be mapped), “Key attribute”, “State” (active or inactive) and “If the element disappears in PI” (“Change” — what to do with the entry and which attributes give the validity dates; available after binding a registry). Each column header has a hint ⓘ. The “Events from PI” tab offers only entities that are not attributes.

What to know about schedules:

- A schedule is bound to an entity, not to a connection: one entity, one schedule. Its format is a cron expression of 6–7 fields (seconds, minutes, hours, day of month, month, day of week, year). Example: “0 0 * * * ?” — every hour. A five-field Unix cron does not fit. Time is counted in server time.
- The “Overlap window” (from 1 to 366 days, 7 by default): each run re-reads the data for this window. Missed intervals of up to 45 days are collected by catch-up.
- One run is limited to 15 minutes. If the source is unavailable or the limit is exceeded, the run gets the status “with issues”, and what was not collected goes to catch-up.
- If needed, a schedule can be made dependent on another schedule of the same connection: until that one has run, the start is skipped. This is a delay, not a loss: the data is picked up by the following runs.
- Schedule changes take effect at once on the node that accepted them. If the application runs on several nodes, restart the others.
- For the address of an SQL source, only ASCII characters are allowed: give an IP address or a name in punycode format.

The “Add PI data” wizard, way “AF templates” (PI-FLOW v2). The tree opens level by level and only when you expand it, so large AF databases stay fast: an element template → the attributes of the template (the same for every element) and its elements (50 at a time, “Show more”) → the attributes of an element. Element names in AF may repeat (for example, two “1300-EDV-001” in different branches); such rows are marked “name repeats”, and the full path tells them apart. What you choose is pinned above the tree — kind, “template › element › attribute” and the full AF path of the element (other places of the same element are listed below it); “Clear” removes the choice. An attribute does not go alone: ECR takes its template and reads the chosen attribute for every element of it; on step 2 the attribute is already ticked. On the right, “Real values from PI” shows the current values of the first elements (a chosen element — only its row) with the same template query the collection will use; nothing is saved. On the methodology, “Read by the script” has the column “Where the data comes from”: the source, the entity and the PI attribute that fill the field, or “Entered in the document or calculated”; the calculation streams of the methodology are listed above the table.

## A4.2. Mapping preview

![Mapping preview: an empty state, sources are not set up](img/admin/admin_mapping.webp)

The screen shows, with real values, which source attribute fills which cell: a wrong unit or row is visible before it gets into a report. In the screenshot the collection sources are not set up, so you see only the empty state and the “Set up sources” button.


## A4.3. PI data

![PI data: an empty state, sources are not set up](img/admin/admin_pi-data.webp)

The screen shows what collection actually brought from PI by the source tag: a chart for a period of up to a year, raw points, collection coverage and the reasons why values did not get into documents. The screen itself does not go to PI: it shows what collection has already saved. So it works even when PI is unavailable.

When sources are set up, the screen has:

- a choice of entity, tag and period (the last 24 hours, 7, 30, 90 days, the current or last calendar year; at most 400 days). The choice is written into the page address, and you can share the link;
- a chart of the minimum, maximum and average;
- “collection coverage” — what share of the period was collected successfully and where there were gaps. A gap means “not collected”, not “the sensor was silent”;
- raw points, 100 per page: the time, the value in the source unit, the quality, the time it was received;
- the reasons why values did not get into documents (a closed period, a manual value, incomplete coverage);
- export to CSV. Every export is written to the security log. If there are more than 100,000 rows, narrow the period;
- the PI events mode (Event Frames): a list of events for the period, attribute values, a comparison with the cell (“matches”, “manual edit”, “not written” with a reason, and other marks).

For a document user, the same data path is visible in the cell side panel (section 4.12).

## A4.4. Data pipeline

![Data pipeline: an empty state, sources are not set up](img/admin/admin_pipeline.webp)

Until collection sources are set up, the screen shows only the heading and the “Set up sources” button.

## A4.5. Dependency graph

![Document dependency graph: levels, sources and consumers](img/admin/dependency-graph.webp)

The screen shows which documents read data from which source documents, in what order they are calculated and what proves it. In the screenshot: “Templates in the graph: 4; “source → consumer” links: 1”.

The links are drawn as a diagram. Each column is a calculation level, each box is a template, each arrow goes from the source to the document that reads it.

- “Level 1 · calculated first” — templates that do not read data from other documents.
- “Level 2 · after level 1” and further — calculated after the documents of the previous levels.
- A source box has the mark “Source”, its admission (“Any data” or “Approved only”) and “Auto-recalculation” or “No auto-recalculation”.
- A consumer box shows how it reads the source: “whole year” or “same period”, “formulas” (template formulas), “methodologies”. A solid arrow means template formulas, a dashed one means methodologies only.
- Point at a box to highlight its whole path: all its sources and all documents that depend on it.
- Click a box or an arrow (or press Tab to reach a box and Enter) to open the details on the right: “Source of direct references” with its consumers, “Reads source data”, the expandable block “What proves it”, and for a source the switches “Any data” / “Approved only” and “Recalculate dependent documents automatically” (A8.1). Esc closes the details.
- “Find a template” highlights boxes by name or code. Templates that read nothing and are read by nobody are listed compactly in the “Without links” group; the “Only with links” switch hides it.


## A4.6. Report datasets

![Report datasets: a list of datasets for external reports](img/admin/admin_report-datasets.webp)

Each dataset is a view in the database that a report reads. Its columns stay the same while the template tables change. So an external report does not break when the template structure changes.

- The “Create dataset” button.
- “Search datasets” — by code, name, report.
- The “Show archived datasets” check box.
- Columns: “Dataset”, “View”, “Templates”, “Read by”, “Revision”, “State” (“PUBLISHED”), “Actions” (the “Archive” button).

To work with reports in SSRS you need a separate account with read-only rights to these views. More in the administrator’s technical guide.

## Frequently asked questions

- **Why are the screens empty?** Collection sources are not set up yet. This is normal; data is entered by hand.
- **The data is collected, but it is not in the document.** Open the “Not applied” tab on the “Sources” screen and look at the reason.
- **The schedule does not run.** Check the cron format (6–7 fields) and that the schedule is switched on.

Step by step: [A12. How to: sources and data](a12-kak-istochniki-i-dannye.md)
