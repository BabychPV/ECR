# A recalculation no longer slows down while others enter data

- Every recalculation of a month asks which columns have changed since the previous one. The question used to read the change journal of all
  documents written in between, so it cost more the more others had entered. Now it reads the entries of the month itself. With 200,000 entries
  of other documents in between and three edits in the month: 33 pages of the database instead of 2,194; with 50,000: 31 instead of 553.
- When the previous recalculation wrote many numbers itself (24,000), it reads 723 to 740 pages. That is less than before beside other documents (2,489)
  and more than before when nobody else worked (298).
- Helps the user: while many people work at the same time, a recalculation waits less for this question. Nothing to do or to set.
- The answer is the same, no number changes. No new rights, no migration.
