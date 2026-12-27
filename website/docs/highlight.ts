// Colors code at build time: the page gets ready spans and no highlighter. The classes are colored in src/docs.css.
import csharp from "@shikijs/langs/csharp";
import json from "@shikijs/langs/json";
import powershell from "@shikijs/langs/powershell";
import shell from "@shikijs/langs/shellscript";
import toml from "@shikijs/langs/toml";
import xml from "@shikijs/langs/xml";
import { createCssVariablesTheme, createHighlighterCoreSync } from "shiki/core";
import { createJavaScriptRegexEngine } from "shiki/engine/javascript";
import type { Block } from "./model.ts";

export const languages = ["csharp", "json", "powershell", "shellscript", "toml", "xml"] as const;
export type Language = typeof languages[number];

const theme = createCssVariablesTheme({ name: "page", variablePrefix: "--", fontStyle: false });
const highlighter = createHighlighterCoreSync({ themes: [theme], langs: [csharp, json, powershell, shell, toml, xml], engine: createJavaScriptRegexEngine() });

const endings: Record<string, Language> = { cs: "csharp", json: "json", ps1: "powershell", sh: "shellscript", toml: "toml", csproj: "xml", props: "xml", xml: "xml" };
/** The language of a file by its name. */
export const languageOf = (name: string): Language | undefined => endings[/\.(\w+)$/.exec(name)?.[1] ?? ""];

export function code(text: string, label?: string, language?: Language): Block {
  const html = language && highlighter.codeToTokensBase(text, { lang: language, theme: "page" }).map(line => line.map(({ content, color }) => {
    const kind = /^var\(--token-([\w-]+)\)$/.exec(color ?? "")?.[1];
    return kind && kind !== "punctuation" ? `<i class="${kind}">${Bun.escapeHTML(content)}</i>` : Bun.escapeHTML(content);
  }).join("")).join("\n");
  return { kind: "code", text, ...(label ? { label } : {}), ...(html ? { html } : {}) };
}
