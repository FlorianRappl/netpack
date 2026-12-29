import { createMemo } from "solid-js";
import { createStore, produce } from "solid-js/store";

export interface Task {
  id: number;
  name: string;
  done: boolean;
}

export function createTasks(names: string[]) {
  const [state, setState] = createStore<{ tasks: Task[] }>({ tasks: names.map((name, id) => ({ id, name, done: false })) });
  const open = createMemo(() => state.tasks.filter((m) => !m.done).length);
  const add = (name: string) => setState(produce((m) => void m.tasks.push({ id: m.tasks.length, name, done: false })));
  const toggle = (id: number) => setState("tasks", id, "done", (m) => !m);
  return { state, open, add, toggle } as const;
}
