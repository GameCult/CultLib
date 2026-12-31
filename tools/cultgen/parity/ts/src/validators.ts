import type { ValidatedDoc, ValidatedPayload, ValidatedResult } from "./generated";

export function validateValidatedPayload(value: ValidatedPayload): void {
  if (value.label === "forbidden") {
    throw new Error("ValidatedPayload: label must not be 'forbidden'");
  }
  if (value.raw.length === 0) {
    throw new Error("ValidatedPayload: raw bytes must not be empty");
  }
}

export function validateValidatedDoc(value: ValidatedDoc): void {
  if (value.title === "forbidden") {
    throw new Error("ValidatedDoc: title must not be 'forbidden'");
  }
  if (value.payload.length === 0) {
    throw new Error("ValidatedDoc: payload bytes must not be empty");
  }
}

export function validateValidatedResult(value: ValidatedResult): void {
  if (value.invocationId === "forbidden") {
    throw new Error("ValidatedResult: invocationId must not be 'forbidden'");
  }
}
