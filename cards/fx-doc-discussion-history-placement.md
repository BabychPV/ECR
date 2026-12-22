# fx-doc-discussion-history-placement — Discussion and History links sit on the «Document header» row

Статус: planned
Пріоритет: P3
Після: —
Клас: S
Знайшла людина 21.12: «disscution та history перенести ближче до таблиці в рівень з Document header». Now «Discussion» and the history icon sit under the action buttons (Return for edits / More / Approve), in a row of their own above the header.
Правило: for any document, template and screen width, «Discussion» and «History» are on the same row as the «Document header» toggle, aligned right, with no extra row above it.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-0 | the human's document: Discussion and History on the «Document header» row, no empty row under the action buttons; screenshot 1366/1600 px | e2e + screenshot | |
| AC-1 | [TEST] geometry test (same row as the header toggle, right-aligned, no wrap, no clipping), red before | e2e run | |
| AC-U | same on another template/document (collapsed and expanded header, a document without a header) | e2e | |
