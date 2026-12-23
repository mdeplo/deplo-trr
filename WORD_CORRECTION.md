# Word correction (deplo-trr fork)

**Correct words with an Italian dictionary** in the squash dialog (on by
default) checks every recovered word, after the smart vote, against Italian
word frequencies (with English words as a fallback). It is a port of the word
correction of the deplo-text smart squash.

For every word that is not a known word, or whose receptions disagree,
candidate spellings are built from the readings of each character and the
confusions learned from the capture (`e`→`i`, `I`→`J`, `M`→`U`, …), with up to
three substitutions. Each candidate is scored by the probability of the
readings given the candidate times how frequent the candidate is; a word is
replaced only when the best candidate wins by a clear margin, larger for short
words, for more substitutions and for capitalised words. Words split across
lines with a hyphen are evaluated joined. Before deciding, unambiguous single
fixes teach the confusion model the tape's errors.

Also:
- words made only of `@` (`é` in the Italian set) are spaces read wrong;
- `.` read for `n` (`pagi.a` → `pagina`), abbreviations kept (`P.zza`);
- manual corrections collected from real captures (`Assets/Words/overrides_it.tsv`);
- real-word errors no dictionary can see (`delli` → `delle`), when the capture
  shows a systematic `e`→`i` confusion.
- `ori` or `orj` before a time (`ori 20.30`) is `ore`; elsewhere `ori` is a word
  and stays;
- the day and month of the page header (`Vin 18 Ako` → `Ven 18 Ago`,
  `Sa 23 /tt` → `Sa 23 Ott`): only where the header reads day, number, month,
  and only one wrong character per name. When two names are equally close
  (`Mir`: `Mar` or `Mer`) the confusions of the capture decide, or it stays.

The report lists every change (`RecoverySquashReport.WordChanges`).

### Confusions of the capture

Tapes that read `e` as `i` or `j` leave words that a fixed margin would not
touch; the confusions the capture shows at least 20 times relax it:
- a word of 5 or 6 letters may take two substitutions when both are such
  confusions (`viinj` → `viene`, `oltti` → `oltre`, `ptizzo` → `prezzo`);
- a capitalised word needs a smaller extra margin when its substitutions are
  such confusions (`Notizii` → `Notizie`, `Pir` → `Per`);
- an article or articled preposition before a word decides between endings
  the word alone cannot tell apart (`dei giornj` → `giorni`, `le ultimj` →
  `ultime`); it adds to the readings, never overrides them;
- a token with a parenthesis or a quote inside is tried whole first
  (`AUDI(EL` → `AUDITEL`), then in parts (`impaginazionj(pppz` →
  `impaginazione(pppz`).

On c5, c5_2 and tmc this corrected 60, 88 and 34 more words (`ptovj` →
`prove` 38 times); reviewing them by hand, nearly all are right, a few names
are doubtful (`Cecili` → `Cecile`). Words still ambiguous without an article
(`Variazionj`, `annj`) are left as read.

An unknown word read clearly (at least 90% of three or more receptions on every
letter) in four or more places of the recording is a word of that service, not a
misreading: it is changed only along a confusion the capture keeps making. On
i1_2 this keeps 317 words that a frequent dictionary word used to replace: VTN
(was VPN), Bipop (Bipod), TORIC (TOPIC), `->ROMA` (`-AROMA`), EDITEL (EDITED).

## Results

- On the 16.37 capture, agreement of the deplo-trr smart squash with the
  deplo-text smart squash rose from 96.78% to 98.45% of characters (differing
  characters halved), 12,212 words corrected, in 45 seconds.
- On r4: `RJTJQUATTRO` → `RETEQUATTRO`, `SOTTOTJTOLATI` → `SOTTOTITOLATI`,
  `tecnjche` → `tecniche`, `impaoinbzione` → `impaginazione`,
  `lànfdi` → `lunedi`, `sbbato` → `sabato`.

Words too damaged to be recognised as words (many symbols, or more than three
wrong letters) are left alone. Training the deconvolution patterns on the tape
(see [TAPE_PATTERNS.md](TAPE_PATTERNS.md)) removes most of those at the source.

Word frequencies: wordfreq (CC BY-SA 4.0), see `THIRD_PARTY_NOTICES.md`. The
hunspell word list that deplo-text also uses is not included.
