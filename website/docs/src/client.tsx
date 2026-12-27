import { hydrateRoot } from "react-dom/client";
import type { Topic } from "../model.ts";
import { App } from "./App.tsx";

const data = document.getElementById("docs")!;
const root = JSON.parse(data.textContent!) as Topic;
hydrateRoot(document.getElementById("page")!, <App root={root} agents={data.dataset.agents!} />);
