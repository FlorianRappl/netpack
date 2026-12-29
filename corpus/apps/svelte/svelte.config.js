import { readFile } from "node:fs/promises";
import { join } from "node:path";

// Something that only works if it is applied: `@accent` is no valid value.
const variables = {
  async style({ content, filename }) {
    const file = join(filename, "..", "variables.json");
    const values = JSON.parse(await readFile(file, "utf8"));
    return { code: content.replace(/@(\w+)/g, (_, name) => values[name]), dependencies: [file] };
  },
};

export default { preprocess: [variables], compilerOptions: { runes: true } };
