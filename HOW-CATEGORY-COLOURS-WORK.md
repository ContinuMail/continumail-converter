# How baked-in category colours work

ContinuMail bakes your Outlook **category colours** directly into every converted PST that has coloured categories, so they travel with
the file — no Outlook automation, no COM, no add-in, no separate "apply" step.

## The mechanism

Outlook stores its **master category list** — the mapping of category *name* → *colour* — as a hidden
configuration message (`IPM.Configuration.CategoryList`) in a store's Calendar folder. The list itself is a
small XML document (`PidTagRoamingXmlStream`, per MS-OXOCFG).

At convert time, ContinuMail builds that list from your sources — Thunderbird mail **tags** plus **calendar
and task categories** (each with the colour Thunderbird shows: your profile's colour override if set,
otherwise Thunderbird's own computed default, as the nearest of Outlook's 25 colours) — and writes it, as that exact hidden configuration message,
into a top-level `Calendar` folder of the converted PST. Every categorized item already carries its category
*names*; this baked list is what turns those names into *colours*.

## Where colours appear

Outlook uses the list of a PST when the PST says which folder is its calendar (`PidTagIpmAppointmentEntryId` of the top
folder, MS-OXOSFLD 2.2.3). ContinuMail writes that, so the colours show in every PST that you open, not only in the
default data file. PSTs made before 0.4.0 lack it. See **[Viewing category colours](VIEWING-CATEGORY-COLOURS.md)**.

By default each PST, including each split part, carries colour definitions for its own items.
To put the combined list in every PST, choose **List all tags in every PST** in the app, or set
`"includeAllCategories": true` at the top level of the CLI JSON configuration. This also shares unused profile tags and category names from other
outputs. Use that option only if every recipient should see the entire list.

## Scope

- Classic Outlook on Windows only. New Outlook and Outlook on the web can't open local PST files.
- Whether uploading a converted PST into an Exchange / Microsoft 365 mailbox surfaces the colours in Outlook
  on the web is untested.
