# Going public: the checklist

The repository is private. Making it public is a one-way switch in one respect that matters: anything in
the git history is public from the moment it is flipped, including things that were deleted later.

This is the list of what has to be true first. It is a checklist, not a plan of work.

## 1. History, not just the current tree

- [ ] `python3 scripts/secrets_sweep.py` over **every** ref, and read the output rather than the summary.
      Last run: 10 refs, 958 blobs, 12 binary blobs skipped, no credential-shaped string found.
- [ ] Confirm the tokens this project's own agents use are in no blob. Last checked by containment (the
      script reads the token, scans every blob for those bytes, prints a boolean): not present.
- [ ] Grep the history for the owner's personal identifiers - machine name, Windows username, e-mail,
      ngrok addresses he has actually used - not just for keys. `git log -p --all -S "<term>"`.
- [ ] Read the commit messages. They are written in the owner's voice and describe his machine, his
      evening, and what he asked for. That is fine to publish or it is not; decide deliberately.
- [ ] Anything that turns out to be in history is handled by **rotating the secret first**, then deciding
      whether a rewrite is worth it. A rotated key in an old commit is a historical curiosity; a live one
      is an incident.

## 2. The evidence files

- [ ] `tests/*-verified.json`, `docs/evidence/**` and every screenshot: open them and look. The dashboard
      frames show the machine name, the Windows user, the data directory and the tunnel address. On a CI
      runner that is `runneradmin` and it is harmless; a frame from the owner's laptop is his name.
- [ ] Confirm no evidence file contains a token, a pairing code that has not expired, or a tunnel URL that
      still answers.
- [ ] Decide whether the evidence stays in the repository at all. It is the reason the claims in the README
      are checkable, and it is also the part most likely to carry something personal.

## 3. Licence and dependencies

- [ ] Choose a licence and add `LICENSE`. MIT or Apache-2.0 are the usual answers; Apache-2.0 adds an
      explicit patent grant, which matters for a tool that ships binaries.
- [ ] Check the licences of what ships: the MCP C# SDK, SQLite, NSIS, and anything in `installer/`.
      A `THIRD-PARTY-NOTICES` file is the cheap way to be right.
- [ ] Decide what the licence does **not** cover: the name, the icon, the `Instinct` marks.

## 4. A stranger's first ten minutes

- [ ] The README's first screen answers: what it does, what it costs to run, what it can do to their
      machine, and how to uninstall it.
- [ ] The SmartScreen warning is explained before they meet it, with the hash check next to it.
- [ ] The ngrok requirement is stated with its free-plan limits, because that is a signup a stranger did
      not expect.
- [ ] `/install.md` is written for an agent, and a person who is not the owner can follow it: pair, connect
      a client, run one tool, and find the audit journal afterwards.
- [ ] There is a working answer for "what happens if I delete the data directory" and "how do I get rid of
      the tunnel completely".

## 5. The repository's own posture

- [ ] Private vulnerability reporting is enabled (Security -> Advisories), and `SECURITY.md` is linked from
      the README.
- [ ] Issue and pull-request templates that ask for the version and the audit row, so reports arrive with
      evidence.
- [ ] Stale branches removed: `pr1`, `pr2` and anything else left over from an experiment. A public
      repository's branches are public too.
- [ ] The default branch is the one that should be read first, and it builds.
- [ ] CI needs no secrets for a green run. The real-tunnel job is skipped without `NGROK_AUTHTOKEN` and
      says so in its own name; check that nothing else quietly needs one.

## 6. After the switch

- [ ] Tag the public state so the first public commit is identifiable.
- [ ] Watch the first issues for anyone pasting a pairing code or a tunnel URL into a public thread, and
      answer by asking them to rotate rather than by deleting the evidence.
- [ ] Keep publishing releases the same way: new tag, published hash, the asset downloaded back and
      compared. The habit is what makes the hashes worth anything.
