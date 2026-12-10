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

## Not ported

The word-level correction with a dictionary, the vote between pages on recurring
rows, the rescue of rarely received subpages by word quality and the soft
deconvolution candidates exist only in `deplo-text`.
