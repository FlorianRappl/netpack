import { createSignal, For, lazy, Show, Suspense, type Accessor, type JSX } from "solid-js";
import { Dynamic, Portal } from "solid-js/web";
import { createTasks, type Task } from "./store";

const Details = lazy(() => import("./Details"));

declare module "solid-js" {
  namespace JSX {
    interface Directives {
      mark: string;
    }
  }
}

function mark(element: HTMLElement, value: Accessor<string>) {
  element.dataset.mark = value();
}

function Row(props: { task: Task; onToggle: (id: number) => void; children?: JSX.Element }) {
  return (
    <li classList={{ done: props.task.done }}>
      <button onClick={[props.onToggle, props.task.id]}>{props.task.name}</button>
      {props.children}
    </li>
  );
}

export function App(props: { title: string }) {
  const { state, open, add, toggle } = createTasks(["one", "two"]);
  const [name, setName] = createSignal<string>("");
  const [isOpen, setOpen] = createSignal(false);

  return (
    <>
      <h1 use:mark={props.title} style={{ color: "rgb(1, 2, 3)" }}>
        {props.title} {open()}/{state.tasks.length}
      </h1>
      <form
        onSubmit={(e) => {
          e.preventDefault();
          add(name());
          setName("");
        }}
      >
        <input value={name()} onInput={(e) => setName(e.currentTarget.value)} />
        <button id="add">Add</button>
      </form>
      <ul>
        <For each={state.tasks}>{(task, i) => <Row task={task} onToggle={toggle}><i>{i() as number}</i></Row>}</For>
      </ul>
      <button id="more" onClick={() => setOpen(true)}>More</button>
      <Show when={isOpen()} fallback={<p id="closed">closed</p>}>
        <Suspense fallback={<p id="loading">loading</p>}>
          <Details count={state.tasks.length} />
        </Suspense>
      </Show>
      <Portal><Dynamic component="aside">{open()}</Dynamic></Portal>
    </>
  );
}
