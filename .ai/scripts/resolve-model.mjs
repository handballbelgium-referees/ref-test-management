#!/usr/bin/env node
import { readFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

import { validate, route } from "../core/route.mjs";

function profile(root) {
  return JSON.parse(readFileSync(path.join(root, ".ai", "project.json"), "utf8"));
}

const script = fileURLToPath(import.meta.url);
const defaultRoot = path.resolve(path.dirname(script), "../..");
const providers = ["claude", "codex", "github-copilot"];
const agents = ["implementer", "auditor", "reviewer"];

function keys(value, expected, location, optional = []) {
  if (value === null || typeof value !== "object" || Array.isArray(value)) {
    throw new Error(`${location}: expected an object`);
  }
  for (const key of expected) {
    if (!Object.hasOwn(value, key)) throw new Error(`${location}: missing ${key}`);
  }
  for (const key of Object.keys(value)) {
    if (!expected.includes(key) && !optional.includes(key)) throw new Error(`${location}: unknown key ${key}`);
  }
}

function model(value, location) {
  if (value !== null && (typeof value !== "string" || value.trim() !== value ||
      !/^[a-zA-Z0-9][a-zA-Z0-9._:/-]*$/.test(value))) {
    throw new Error(`${location}: expected null or a nonempty model ID (letters, digits, . _ : / -)`);
  }
}

/** Validate the whole shared config; live model availability remains a host concern. */
export function loadModelConfig(root = defaultRoot) {
  const file = path.join(root, ".ai", "models.json");
  let config;
  try {
    config = JSON.parse(readFileSync(file, "utf8"));
  } catch (error) {
    if (error instanceof SyntaxError) throw new Error(".ai/models.json: invalid JSON", { cause: error });
    throw error;
  }
  const specialists = Object.keys(validate(profile(root)).roles);
  keys(config, providers, ".ai/models.json");
  for (const provider of providers) {
    const entry = config[provider];
    keys(entry, ["default", "agents"], provider);
    model(entry.default, `${provider}.default`);
    keys(entry.agents, agents, `${provider}.agents`, specialists);
    for (const agent of Object.keys(entry.agents)) model(entry.agents[agent], `${provider}.agents.${agent}`);
  }
  return config;
}

/** An explicit override, including null for host inheritance, beats repository defaults. */
export function resolveModel(root, provider, agent, { override } = {}) {
  if (!providers.includes(provider)) throw new Error(`unknown provider: ${provider}; choose ${providers.join(", ")}`);
  if (!agents.includes(agent) && !Object.hasOwn(validate(profile(root)).roles, agent)) throw new Error(`unknown agent: ${agent}; choose ${agents.join(", ")}`);
  const config = loadModelConfig(root);
  if (override !== undefined) model(override, "explicit override");
  return {
    provider,
    agent,
    model: override !== undefined ? override : config[provider].agents[agent] ?? config[provider].default,
  };
}

/** Keep an unverified preference separate from the model eligible for a real task. */
export function resolveTask(root, provider, surface, tags, capabilities = [], options = {}) {
  const task = route(profile(root), provider, surface, tags, capabilities);
  if (task.state === "investigate-only") return task;
  const preference = resolveModel(root, provider, task.owner, options);
  model(task.model, "task model");
  const explicit = options.override !== undefined;
  return {
    ...task, preference: preference.model,
    source: explicit ? "explicit" : task.source,
    assignments: task.assignments.map(assignment => {
      if (!explicit || assignment.duty !== "owner") return assignment;
      // Only the duty survives. The displaced recommendation's evidence
      // cannot attest a fresh choice, even when both model IDs are equal.
      const { role, duty, task, tier, access } = assignment;
      return { role, duty, task, tier, access, model: preference.model,
        source: "explicit", observed: null, score: null, verified: null };
    }),
    model: explicit ? preference.model : task.model,
    selection: explicit ? "Check explicit choice against host and required capabilities" : task.selection,
    requiresHostCheck: true,
  };
}

if (process.argv[1] && path.resolve(process.argv[1]) === script) {
  try {
    const args = process.argv.slice(2);
    if (args[0] === "--task" && args.length >= 4) {
      const [, provider, surface, ...rest] = args;
      const tags = rest.filter(t => !t.startsWith("+"));
      const capabilities = rest.filter(t => t.startsWith("+")).map(t => t.slice(1));
      console.log(JSON.stringify(resolveTask(defaultRoot, provider, surface, tags, capabilities)));
    } else if (args.length !== 2) {
      throw new Error("usage: node .ai/scripts/resolve-model.mjs <claude|codex|github-copilot> <role> OR --task <provider> <surface> <tags...>");
    } else console.log(JSON.stringify(resolveModel(defaultRoot, args[0], args[1])));
  } catch (error) {
    console.error(`resolve-model: ${error.message}`);
    process.exitCode = 2;
  }
}
