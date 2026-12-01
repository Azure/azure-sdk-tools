import { stripVTControlCharacters } from "node:util";
import { afterEach, describe, expect, it, vi } from "vitest";
import { checkDebugLogging, Logger } from "../src/log.js";

describe("Logger", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("formats strings and non-string values without throwing", () => {
    const logSpy = vi.spyOn(console, "log").mockImplementation(() => {});
    const infoSpy = vi.spyOn(console, "info").mockImplementation(() => {});
    const warnSpy = vi.spyOn(console, "warn").mockImplementation(() => {});
    const errorSpy = vi.spyOn(console, "error").mockImplementation(() => {});

    const err = new Error("something failed");

    Logger("plain", 42);
    Logger.info("info message");
    Logger.warn("warn message");
    Logger.error(err);
    Logger.success("done");

    expect(stripVTControlCharacters(String(logSpy.mock.calls[0]?.[0]))).toBe("plain 42");
    expect(stripVTControlCharacters(String(infoSpy.mock.calls[0]?.[0]))).toBe("info message");
    expect(stripVTControlCharacters(String(warnSpy.mock.calls[0]?.[0]))).toBe("warn message");
    expect(stripVTControlCharacters(String(errorSpy.mock.calls[0]?.[0]))).toBe(
      "Error: something failed",
    );
    expect(stripVTControlCharacters(String(infoSpy.mock.calls[1]?.[0]))).toBe("done");
  });

  it("writes debug output including non-string values when debug logging is enabled", () => {
    const debugSpy = vi.spyOn(console, "debug").mockImplementation(() => {});

    Logger.debug("ignored before enabling");
    expect(debugSpy).not.toHaveBeenCalled();

    checkDebugLogging({ debug: true });
    Logger.debug("debug", new Error("details"));

    expect(debugSpy).toHaveBeenCalledOnce();
    expect(stripVTControlCharacters(String(debugSpy.mock.calls[0]?.[0]))).toBe(
      "debug Error: details",
    );
  });
});
