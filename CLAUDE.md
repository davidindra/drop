# drop — instructions for Claude

drop is a self-hosted service to share files and HTML sites (similar to filebin.net and
Claude Artifacts). It is an ASP.NET Core (.NET 10) application with SQLite and a blob store
on disk. See `README.md` for the features and `docs/PLAN.md` for the scope and the status.

## Language rules (mandatory)

1. **Write all content of the repository in English.** This applies to code, identifiers,
   comments, log messages, error messages, tests, documentation, plans (`docs/*.md`), this
   file, configuration examples and commit messages.
2. **Write code comments and documentation in ASD-STE100 Simplified Technical English**
   (see the rules below).
3. **Czech text is permitted only in `src/Drop/Localization/cs.json`.** It contains the Czech
   translations of the user interface. Write the English text in the code and add the Czech
   translation to `cs.json` (see "User interface text" below).
4. **Talk to the user (David) in Czech.** The language rules apply to the repository only,
   not to the conversation.

### Enforcement

The rules are checked automatically. Do not bypass the checks (for example with
`git commit --no-verify`). If a check fails, correct the text.

- `tools/check-english` finds Czech letters in tracked files. Run it before each commit.
- Git hooks in `.githooks/` run the check on staged files (`pre-commit`) and on the commit
  message (`commit-msg`). After a new clone, enable them: `git config core.hooksPath .githooks`.
- The CI workflow runs `tools/check-english` on all files.
- A Claude Code hook (`.claude/settings.json`) runs the check after each Write or Edit and
  returns an error if Czech text is found.

The check finds only letters with Czech diacritics. Czech words without diacritics are not
found, but rule 1 applies to them too.

### ASD-STE100 rules for comments and documentation

- Use simple and common words. Use one word for one meaning and keep the terms consistent
  (for example "artifact", "version", "content domain", "viewer").
- Write short sentences: procedures 20 words maximum, descriptions 25 words maximum.
- Write one instruction in one sentence. Use the imperative for instructions
  ("Delete the blob.", not "The blob should be deleted.").
- Use the active voice. Use the present tense, past tense and future tense only.
- Do not use "-ing" words as nouns or adjectives (write "the upload request", not "the
  uploading request"), except technical names.
- Use articles ("the", "a") and do not omit them.
- Do not use phrasal verbs when a simple verb is available ("start", not "set up";
  "examine", not "look into").
- Write a maximum of six sentences in a paragraph.
- In code comments, tell why the code does something, not only what it does.

## User interface text

- `Drop.Localization.Text` (`T`) translates English text to the language of the request
  (cookie `drop-lang`, else the `Accept-Language` header, else English).
- In Razor pages: `@T["Upload"]`, `@T.Format("Expires {0}", date)`,
  `@T.Plural(n, "{0} file", "{0} files")`.
- In C#: inject `Text`. A `DropException` message is an English template; the error
  middleware translates it.
- In JavaScript: `t("English text", arg0, ...)` and `plural(n, one, other)` read the
  dictionary that the layout puts into `<script type="application/json" id="drop-i18n">`.
- Add the Czech translation of each new English text to `src/Drop/Localization/cs.json`
  (`strings` for simple text, `plurals` for counts with the forms 1 / 2-4 / 5+).
  A test makes sure that all keys in `cs.json` are used and that the placeholders agree.

## Work

- Build and test: `dotnet build` and `dotnet test` in the repository root.
- Development instance: svc `drop-dev` in the devenv (https://david-homelab:32089,
  `DROP_DEV_AUTH=true`). Restart it after a change: `svc restart drop-dev`.
- Test the user interface in a real browser (headless Chrome with Puppeteer) when you change
  it. The test server does not execute JavaScript or apply cookie rules.
- Production: https://drop.davidindra.cz, homelab service `drop-app` (port 33089). CI builds
  `ghcr.io/davidindra/drop:edge` from `main`.
- Commit when a change is complete and the tests pass. **Push only when the user tells you
  to.**
- Commit messages: English, imperative subject line, ASD-STE100 body.
