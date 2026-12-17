-- Schema version 26: the words one letter apart from a term.

-- FTS5's own vocabulary over the passages' index, one row per occurrence of a word (instance: term, doc, col, offset), the
-- word as the tokenizer stores it (lowercased, accents folded). It holds no data of its own: it reads the index, so the
-- passages stored before are read through it with no re-indexing, and a passage deleted leaves it with its index entries.
-- It carries no owner: the store reads it only joined to meeting_passage by doc (the passage's seq) and filtered on the
-- passage's owner, so that an owner's search never lists a word only another owner's meetings hold.
CREATE VIRTUAL TABLE meeting_passage_vocabulary USING fts5vocab(meeting_passage_fts, instance);
