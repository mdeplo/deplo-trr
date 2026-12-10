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

The report lists every change (`RecoverySquashReport.WordChanges`).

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
