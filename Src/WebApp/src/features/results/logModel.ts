import type { LogAppended, LogLine, LogSnapshot } from "../../types/domain";
import { isProblem } from "./logFormat";

/**
 * How many lines the page keeps. A run at debug level writes thousands, the list is drawn line by line, and every
 * batch copies it, so the page holds the latest ones and says how many older ones it let go of. The host keeps the lot.
 */
export const MAX_LOG_LINES = 5000;

/** What the page holds of the log. */
export interface Held {
  /** The newest revision the page has taken in. */
  revision: number;
  /** The revision of the last whole log taken (`log.get`, `log.cleared`): a batch at or below it is already in it, or from before a clear. */
  floor: number;
  lines: LogLine[];
  /** How many of the oldest lines were let go to stay within `MAX_LOG_LINES`, since the log was last cleared. */
  trimmed: number;
  /** The id of the newest Debug/Info line let go: ids only rise, so nothing at or below it is taken back in. */
  trimmedId: number;
  /** The id of the newest Success line let go when Debug/Info lines were exhausted. */
  trimmedSuccessId: number;
  /** The id of the newest problem line (Warning/Error) let go when problems themselves exceeded `MAX_LOG_LINES`. */
  trimmedProblemId: number;
}

export const emptyLog: Held = { revision: 0, floor: 0, lines: [], trimmed: 0, trimmedId: 0, trimmedSuccessId: 0, trimmedProblemId: 0 };

const isSuccess = (line: LogLine) => line.level === "Success";

/**
 * Lets go of the oldest lines beyond the bound, matching backend `LogBuffer.FindEvictionIndex`:
 * Debug/Info first, then Success, then Warning/Error.
 */
function bounded(held: Held): Held {
  const excess = held.lines.length - MAX_LOG_LINES;
  if (excess <= 0) return held;

  let lowCount = 0;
  let successCount = 0;
  for (const line of held.lines) {
    if (isProblem(line)) continue;
    if (isSuccess(line)) successCount++;
    else lowCount++;
  }

  let lowRemaining = Math.min(excess, lowCount);
  const afterLow = excess - lowRemaining;
  let successRemaining = Math.min(afterLow, successCount);
  let problemsRemaining = afterLow - successRemaining;
  const kept: LogLine[] = [];
  let maxDroppedId = held.trimmedId;
  let maxDroppedSuccessId = held.trimmedSuccessId;
  let maxDroppedProblemId = held.trimmedProblemId;

  for (const line of held.lines) {
    if (isProblem(line)) {
      if (problemsRemaining > 0) {
        problemsRemaining--;
        if (line.id > maxDroppedProblemId) maxDroppedProblemId = line.id;
      } else {
        kept.push(line);
      }
    } else if (isSuccess(line)) {
      if (successRemaining > 0) {
        successRemaining--;
        if (line.id > maxDroppedSuccessId) maxDroppedSuccessId = line.id;
      } else {
        kept.push(line);
      }
    } else if (lowRemaining > 0) {
      lowRemaining--;
      if (line.id > maxDroppedId) maxDroppedId = line.id;
    } else {
      kept.push(line);
    }
  }

  return {
    ...held,
    lines: kept,
    trimmed: held.trimmed + excess,
    trimmedId: maxDroppedId,
    trimmedSuccessId: maxDroppedSuccessId,
    trimmedProblemId: maxDroppedProblemId,
  };
}

/**
 * Adds the lines of a batch that the log does not hold yet. A batch at or below the last whole log is stale and changes
 * nothing. Batches can overtake each other on the way: the lines of one that arrives after a newer batch are put where
 * their ids belong, not dropped.
 */
export function appendBatch(held: Held, batch: LogAppended): Held {
  if (batch.revision <= held.floor) return held;
  const revision = Math.max(held.revision, batch.revision);
  const lastId =
    held.lines.length > 0
      ? held.lines[held.lines.length - 1].id
      : Math.max(held.trimmedId, held.trimmedSuccessId, held.trimmedProblemId);
  const candidates = batch.lines.filter((line) =>
    isProblem(line)
      ? line.id > held.trimmedProblemId
      : isSuccess(line)
        ? line.id > held.trimmedSuccessId
        : line.id > held.trimmedId,
  );

  if (candidates.every((line) => line.id > lastId)) {
    return bounded({ ...held, revision, lines: candidates.length > 0 ? [...held.lines, ...candidates] : held.lines });
  }

  const have = new Set(held.lines.map((line) => line.id));
  const fresh = candidates.filter((line) => !have.has(line.id));
  return bounded({ ...held, revision, lines: fresh.length > 0 ? [...held.lines, ...fresh].sort((a, b) => a.id - b.id) : held.lines });
}

/** Takes a whole log in place of the held one, unless the held one is newer. */
export function replaceLog(held: Held, snapshot: LogSnapshot): Held {
  if (snapshot.revision < held.revision) return held;
  return bounded({
    revision: snapshot.revision,
    floor: snapshot.revision,
    lines: snapshot.lines,
    trimmed: 0,
    trimmedId: 0,
    trimmedSuccessId: 0,
    trimmedProblemId: 0,
  });
}
