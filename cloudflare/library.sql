CREATE TABLE IF NOT EXISTS invites (
  id TEXT PRIMARY KEY, hash TEXT NOT NULL UNIQUE, expires INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS sessions (
  hash TEXT PRIMARY KEY, invite TEXT NOT NULL REFERENCES invites(id) ON DELETE CASCADE,
  expires INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS questions (
  day TEXT NOT NULL, invite TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS daily_questions ON questions(day, invite);
CREATE VIRTUAL TABLE IF NOT EXISTS passages USING fts5(
  document UNINDEXED, location UNINDEXED, content UNINDEXED, search_content, tokenize='unicode61 remove_diacritics 2'
);
CREATE TABLE IF NOT EXISTS sales (
  row_number INTEGER PRIMARY KEY, segment TEXT, country TEXT, product TEXT,
  year INTEGER, units REAL, sales REAL, profit REAL
);
