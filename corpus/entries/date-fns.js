import { addDays, format } from "date-fns";
import { de } from "date-fns/locale";

const date = addDays(new Date(2024, 1, 27), 3);
console.log(format(date, "yyyy-MM-dd"), format(date, "EEEE, d. MMMM", { locale: de }));
