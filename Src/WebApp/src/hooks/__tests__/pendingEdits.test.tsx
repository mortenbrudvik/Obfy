import { render, screen } from "@testing-library/react";
import { useEffect, useLayoutEffect, useState } from "react";
import { describe, expect, it, vi } from "vitest";
import { flushPendingEdits, usePendingEdit } from "../pendingEdits";

/**
 * A box whose text arrives after mount, flushed from a layout effect of the commit that shows it: the earliest moment a
 * shortcut can run after the text is on screen, and always before that commit's passive effects. The flush must send
 * the text on screen, not the text of the render before it.
 */
function Box({ sent }: { sent: string[] }) {
  const [draft, setDraft] = useState("");
  useEffect(() => {
    void Promise.resolve().then(() => setDraft("typed"));
  }, []);
  usePendingEdit(async () => {
    sent.push(draft);
    return draft ? "sent" : "idle";
  });
  useLayoutEffect(() => {
    if (draft) void flushPendingEdits();
  }, [draft]);
  return <div>{draft || "empty"}</div>;
}

function FlushEntry({ flush }: { flush: () => Promise<"idle" | "sent" | "failed"> }) {
  usePendingEdit(flush);
  return null;
}

describe("usePendingEdit", () => {
  it("flushesTheTextOfTheCommitThatShowsIt_notTheOneBefore", async () => {
    const sent: string[] = [];
    render(<Box sent={sent} />);

    await screen.findByText("typed");

    // A flush published from a passive effect is still the previous render's, closed over the empty text, so a shortcut
    // pressed right after typing would act on the old value (a stale watermark id in the output).
    expect(sent).toEqual(["typed"]);
  });

  it("mapsRejectedAndThrowingFlushHandlersToFailed_withoutUnhandledRejections", async () => {
    const otherFlush = vi.fn(async () => "sent" as const);
    const rejectingFlush = vi.fn(async () => {
      throw new Error("RPC crashed");
    });
    const throwingFlush = vi.fn(() => {
      throw new Error("sync failure");
    });

    render(
      <>
        <FlushEntry flush={rejectingFlush} />
        <FlushEntry flush={throwingFlush} />
        <FlushEntry flush={otherFlush} />
      </>,
    );

    await expect(flushPendingEdits()).resolves.toBe("failed");
    expect(rejectingFlush).toHaveBeenCalledTimes(1);
    expect(throwingFlush).toHaveBeenCalledTimes(1);
    expect(otherFlush).toHaveBeenCalledTimes(1);
  });
});
