import { z } from "zod";

const Schema = z.object({ id: z.number(), name: z.string().min(2) });
type Model = z.infer<typeof Schema>;

const model: Model = Schema.parse({ id: 1, name: "one", other: true });
const result = Schema.safeParse({ id: "1", name: "" });
console.log(JSON.stringify(model), result.error?.issues.map((m) => m.message).join("; "));
