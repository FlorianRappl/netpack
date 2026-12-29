import { useParams } from "react-router-dom";
import { Dialog, DialogTitle, TextField } from "@mui/material";
import { styled } from "@mui/material/styles";

const Title = styled("h2")(({ theme }) => ({ color: theme.palette.primary.main }));

export default function Details() {
  const { id } = useParams();

  return (
    <main>
      <Title id="title">Details of {id}</Title>
      <TextField label="Name" defaultValue="netpack" />
      <Dialog open>
        <DialogTitle>Dialog</DialogTitle>
      </Dialog>
    </main>
  );
}
