import { styleText } from "node:util";

const logSink = {
  log: (...args: unknown[]) => console.log(...args),
  info: (...args: unknown[]) => console.info(...args),
  warn: (...args: unknown[]) => console.warn(...args),
  error: (...args: unknown[]) => console.error(...args),
  debug: (..._args: unknown[]) => {
    /* no-op */
  },
};

export interface Logger {
  info(...values: unknown[]): void;
  warn(...values: unknown[]): void;
  error(...values: unknown[]): void;
  debug(...values: unknown[]): void;
  success(...values: unknown[]): void;
  (...values: unknown[]): void;
}

function formatMessage(values: unknown[]): string {
  return values.map(String).join(" ");
}

function createLogger(): Logger {
  const direct = (...values: unknown[]) => logSink.log(styleText("reset", formatMessage(values)));
  direct.info = (...values: unknown[]) =>
    logSink.info(styleText("blueBright", formatMessage(values)));
  direct.warn = (...values: unknown[]) => logSink.warn(styleText("yellow", formatMessage(values)));
  direct.error = (...values: unknown[]) => logSink.error(styleText("red", formatMessage(values)));
  direct.debug = (...values: unknown[]) =>
    logSink.debug(styleText("magenta", formatMessage(values)));
  direct.success = (...values: unknown[]) =>
    logSink.info(styleText("green", formatMessage(values)));

  return direct;
}

export function checkDebugLogging(argv: any): void {
  const debug = argv.debug;
  if (debug) {
    logSink.debug = (...args: unknown[]) => console.debug(...args);
  }
}

export const Logger = createLogger();

const bannerText = `
888                                      888 d8b                   888    
888                                      888 Y8P                   888    
888                                      888                       888    
888888 .d8888b  88888b.          .d8888b 888 888  .d88b.  88888b.  888888 
888    88K      888 "88b        d88P"    888 888 d8P  Y8b 888 "88b 888    
888    "Y8888b. 888  888 888888 888      888 888 88888888 888  888 888    
Y88b.       X88 888 d88P        Y88b.    888 888 Y8b.     888  888 Y88b.  
 "Y888  88888P' 88888P"          "Y8888P 888 888  "Y8888  888  888  "Y888 
                888                                                       
                888                                                       
                888                                                       
`;
export function printBanner() {
  Logger.info(bannerText);
}

export const usageText = `
Usage: tsp-client <COMMAND> [OPTIONS]

Use one of the supported commands to get started generating clients from a TypeSpec project. This tool will default to using your current working directory to generate clients in and will use it to look for relevant configuration files. To specify a different directory, use the -o or --output-dir option.`;
