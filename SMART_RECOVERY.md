# Smart recovery (deplo-trr fork)

The squash dialog of this fork has a **Smart recovery** section with three options
meant for bad VHS captures. They port the ideas of the smart squash of the
`deplo-text` fork of vhs-teletext to TeletextRecoveReese. Each option can be turned
off; with all three off, recovery is exactly the upstream one.

## Decide uncertain characters with errors learned from the tape

Wherever enough receptions of a row agree (a 60% majority over at least three
copies), the minority readings show how this tape damages each character: on a
typical capture a space is read as `@`, `e` as `j` or `i`, `n` as `.`, `r` as `t`.
Where receptions disagree, the character is chosen by how often it is broadcast
times how likely the observed readings are given the learned errors, instead of
keeping the best copy. Receptions with a parity error weigh one tenth.

This helps most on pages received only two or three times, where the upstream
vote has to keep one copy's reading.

## Rebuild headers and find recording cuts

Nothing is assumed about the broadcaster's header layout. The clock is searched in
every position and shape (`HH:MM:SS`, `HH:MM`, `HHMMSS`); the packets per second are
estimated from the data; the stream is split into continuous segments where
clock minus stream time is constant (a pause, a cut or a channel change starts a
new one). Per segment, the fixed text (service name, date) is voted over all its
headers and corrected with the learned errors, the page number column is rewritten
from the Hamming page address, and each recovered page gets the clock of its last
complete reception. When the capture has more than one segment, a message lists
them at the end of the squash.

A segment's header is applied to a page only if the page's own receptions agree
with it, so another channel's header is never forced on a page.

## Group receptions by content instead of subcode

On bad tapes subcodes are often misread: receptions of one subpage end up at
several addresses, and different subpages of a rotating page end up at the same
one. With this option the receptions of each decimal page are grouped by content
(comparing only the rows each received), regrouped twice, and nearly identical
groups are merged. Groups received fewer than three times go back to the group
holding their subcode, as grouping by address would do, so a single unreadable
reception does not become a subpage of its own. Every recovered subpage then gets
a unique subcode. This option replaces "Separate rotating contents".

Subpages of a rotating page often share most of the screen (a graphic frame, a
title, a date) and differ only in a few rows of text. When two receptions carry
different subcodes that are both solid — each read in at least three receptions
and in a tenth of the page's receptions, or 0.4 times those of the most received
subcode when that is less, so a rotation of fourteen tables counts too — they are
compared only on the positions
that vary across the page, so the shared frame no longer makes 1/5 and 2/5 look
like one subpage. Misread subcodes are rare and never solid, so their receptions
still join their subpage by content.

## Parts of a page that change

Pages such as the index of Mediavideo keep their frame for hours while a few
rows change: a breaking news line, an advertisement, a box beside the index.
Voting every column over all receptions mixes those texts into one that was
never broadcast. With "Keep the changing parts of a page apart" the receptions
of each row are clustered into versions (at least three receptions each, apart
by more than the reading noise of that row); rows whose versions change together,
such as a headline and the line under it, form a block. Each block is recovered
from its most received version only. Columns that do not change, and all other
rows, still use every reception, so nothing is lost on them.

Rows of the squash that resemble no single reception, before and after:

| tape | before | subpages kept apart | and one version for each block |
| --- | --- | --- | --- |
| i1_2 (Italia 1, 2000, long and good) | 347 | 168 | 5 |
| tmc | 3 | 3 | 1 |
| r1, r4, r4_2, i1, c5, c5_2 | unchanged | | |

On i1_2 the finer comparison of subpages also recovers 1,666 subpages instead of
1,547. Receptions too damaged to form versions (r1) are voted as before.

## More than one service on a tape

The service header filter keeps only pages whose header looks like the
service's. Upstream it learns one service name for the whole capture, so on a
tape holding recordings of two channels the one with more pages won and every
page of the other was dropped: on c5_2, four minutes of CANALE5 followed by
TELEVIDEO, CANALE5 kept only pages 100-103. Here the headers that do not match
the first service make a second one (up to four), when at least five page
addresses share it, its profile has a name (four letters in a row) and its
letters differ from the services already found: the noise headers that the
filter exists to drop are the same name read badly, or no name at all. On c5_2
CANALE5 104-118, 198, 199 and 333 come back; the other captures are unchanged.
This applies to every squash, smart or not.

## Not ported

The word-level correction with a dictionary, the vote between pages on recurring
rows, the rescue of rarely received subpages by word quality and the soft
deconvolution candidates exist only in `deplo-text`.
