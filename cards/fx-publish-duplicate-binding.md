# fx-publish-duplicate-binding — publishing a methodology version fails with 500 on a duplicate binding key

Статус: briefed (22.12, #1449 → інший ПК)
Пріоритет: P1
Після: —
Клас: M
Гілка: lane/fx-publish-duplicate-binding
Знайшов: ms-script-optimize AC-5 (копія live): two methodologies cannot publish a new version, 500 with duplicate key UQ_CalculationBinding; an unchanged clone fails too. Not fixed in git log up to 18.12; blocked since 16.12 waiting for another session.
Правило: a new version of any methodology can be published when its outputs are unchanged; the bindings move to the new version or stay, never collide. Any refusal is a readable message, never a 500.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-0 | on a copy of live: publish an unchanged clone of the methodologies that failed (coordinator) | | |
| AC-1 | red test: publish, clone unchanged, publish again; outputs bound at document level and at project level, two outputs to one cell, an inactive binding with the same key | | |
| AC-U | another methodology and template made in the test | | |
| AC-P | не застосовно: one publish, no new per-row query | — | |
| AC-D | after a refused publish nothing is half-written; after a successful one every output has exactly one active binding, results become stale by the normal rule | | |
