// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

import { Ban, FolderOpen } from "lucide-react";
import { Button } from "@/components/ui/button";
import { openFolder } from "@/lib/engine";
import { Leftovers } from "@/components/OutcomeNotes";
import { cancelledText, type ConvertState } from "@/lib/useConvert";

export function CancelledView({ state, onTryAgain, onConvertAnother }: { state: ConvertState; onTryAgain: () => void; onConvertAnother: () => void }) {
  return (
    <div className="flex flex-1 flex-col">
      <div className="flex items-center gap-3.5">
        <div className="flex size-11 items-center justify-center rounded-full bg-muted">
          <Ban className="size-6 text-foreground" />
        </div>
        <div>
          <h1 className="text-xl font-semibold text-foreground">Conversion cancelled</h1>
          <p className="break-words text-sm text-muted-foreground">
            {cancelledText(state)}
          </p>
        </div>
      </div>
      <Leftovers folders={state.leftovers} />
      <div className="mt-auto flex gap-3 pt-5">
        {(state.outputs.length > 0 || state.outputDir) && (
          <Button variant="outline" onClick={() => void openFolder(state.outputs[0] ?? state.partials[0] ?? state.outputDir)}>
            <FolderOpen /> Open folder
          </Button>
        )}
        <Button variant="outline" onClick={onTryAgain}>Try again</Button>
        <Button variant="outline" onClick={onConvertAnother}>
          Convert another
        </Button>
      </div>
    </div>
  );
}
