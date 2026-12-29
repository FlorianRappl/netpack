import { lazy, StrictMode, Suspense } from "react";
import { createRoot } from "react-dom/client";
import { BrowserRouter, Link, Route, Routes } from "react-router-dom";
import { AppBar, Button, createTheme, CssBaseline, ThemeProvider } from "@mui/material";
import { Home } from "@/pages/Home";

const Details = lazy(() => import("@/pages/Details"));
const theme = createTheme({ palette: { primary: { main: "#123456" } } });

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <ThemeProvider theme={theme}>
      <CssBaseline />
      <BrowserRouter>
        <AppBar>
          <Button component={Link} to="/details/7" color="inherit">Details</Button>
        </AppBar>
        <Suspense fallback={<p>Loading</p>}>
          <Routes>
            <Route path="/" element={<Home />} />
            <Route path="/details/:id" element={<Details />} />
          </Routes>
        </Suspense>
      </BrowserRouter>
    </ThemeProvider>
  </StrictMode>,
);
