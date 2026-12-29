export enum Status {
  Open = "open",
  Done = "done",
}

export interface Task {
  id: number;
  name: string;
  status: Status;
}

export class Tasks {
  items = $state<Task[]>([]);
  open: number = $derived(this.items.filter((m: Task) => m.status === Status.Open).length);

  constructor(private readonly names: readonly string[]) {
    this.items = this.names.map((name, id): Task => ({ id, name, status: Status.Open }));
  }

  add(name: string): void {
    this.items.push({ id: this.items.length, name, status: Status.Open });
  }
}
