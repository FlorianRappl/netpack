import React from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ClockIcon } from "lucide-react";

console.log(renderToStaticMarkup(<ClockIcon size={16} />));
