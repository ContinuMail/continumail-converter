# Viewing category colours in Outlook

ContinuMail Converter carries your Thunderbird tag colours (and calendar/task category colours)
into the converted PST, each as the nearest of Outlook's 25 colours. This page explains how that works and how to see the colours.

> For the underlying mechanism, see **[how baked-in category colours work](HOW-CATEGORY-COLOURS-WORK.md)**.

## What

Every PST with coloured categories has its **master category list baked in** — an
`IPM.Configuration.CategoryList` associated (hidden) item stored in a top-level "Calendar" folder
inside the PST. That list carries each category's name and the Outlook colour nearest to its own (your Thunderbird tag
colour, or Thunderbird's own computed default colour for calendar/task categories that don't have
one). The individual mail, calendar, and task items in the PST already carry the category
**names** as their `Keywords` property; the baked-in list is what tells Outlook which **colour**
each name maps to.

There is no separate "import colours" step, no Outlook automation, and no COM. The colours are
part of the PST file itself, the same as any other converted data — nothing extra to run, nothing
extra to install.

## How to see the colours

Use classic Outlook on Windows. Open the PST with **File → Open & Export → Open Outlook Data File…**. Its mail,
appointments and tasks show their colours, also when the PST is only added next to your own mailbox.

Outlook reads the list of a PST when the PST names its calendar folder (`PidTagIpmAppointmentEntryId` of the top
folder). PSTs made by ContinuMail Converter before 0.4.0 do not. For those, make the PST the default data file of a new
Outlook profile (**Control Panel → Mail → Show Profiles… → Add…**, then **Data Files → Set as Default**), or convert again.

## Limits

- Outlook has 25 colours. Each colour becomes the nearest one.
- New Outlook and Outlook on the web cannot open local PST files. Whether the colours survive an upload to Exchange or
  Microsoft 365 is not tested.
