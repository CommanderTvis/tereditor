import { hydrateRoot } from "react-dom/client";
import type { Topic } from "../model.ts";
import { App } from "./App.tsx";

const data = document.getElementById("docs")!;
const { root, terms } = JSON.parse(data.textContent!) as { root: Topic; terms: Record<string, string> };
hydrateRoot(document.getElementById("page")!, <App root={root} terms={terms} agents={data.dataset.agents!} />);
