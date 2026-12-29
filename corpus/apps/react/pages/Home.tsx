import { useReducer } from "react";
import Button from "@mui/material/Button";
import Typography from "@mui/material/Typography";

export function Home() {
  const [count, add] = useReducer((n: number) => n + 1, 0);

  return (
    <main>
      <Typography variant="h1">Home</Typography>
      <Button variant="contained" id="count" onClick={add}>Count: {count}</Button>
    </main>
  );
}
