# Teletext Level 1.5 mode (deplo-trr fork)

Italian broadcasters, among others, only ever transmitted Level 1.5 teletext. The
spacing attributes 0x0E (double width) and 0x0F (double size) are defined from
Level 2.5 and never occur in their pages: a Level 1.5 receiver shows them as
plain spaces. In a VHS capture of such a service they are reception errors,
usually one bit away from 0x0C (normal size) or 0x0D (double height).

Enable **Preferences → Teletext level → Level 1.5 service** to treat them as
errors everywhere:

- **Deconvolution**: the patterns of 0x0E and 0x0F are removed from the table
  used for displayable characters, so the deconvolution picks the next most
  similar character. When the best match is wrong, the right character is
  usually the second best.
- **Squash recovery**: a recovered row never contains 0x0E or 0x0F. The most
  voted other reading is used; with "Decide uncertain characters with errors
  learned from the tape", the most likely character given all readings. When
  every reception has a Level 2.5 size, double size becomes double height and
  double width becomes normal size.
- **Display**: pages show 0x0E and 0x0F as spaces without effect, like a Level
  1.5 receiver; open pages are redrawn when the preference changes. The double
  width toolbar button is disabled and the double height button switches only
  between normal size and double height.

The preference is saved with the session and is off by default.

Captures deconvolved with vhs-teletext are not affected by the deconvolution
part; the squash and the display still apply.
