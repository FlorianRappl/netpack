import React, { useState } from "react";
import { createRoot } from "react-dom/client";
import { flushSync } from "react-dom";

const App = () => {
  const [n, setN] = useState(0);
  return <button onClick={() => setN(n + 1)}>Clicked {n}</button>;
};

const root = document.getElementById("root")!;
flushSync(() => createRoot(root).render(<App />));
console.log(React.version.split(".")[0], root.innerHTML);
flushSync(() => root.querySelector("button")!.click());
console.log(root.innerHTML);
