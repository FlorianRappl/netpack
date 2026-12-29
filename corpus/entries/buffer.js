// It gets its Buffer from the package of that name, and also uses the global variable.
import iconv from "iconv-lite";

const bytes = iconv.encode("Grüße €", "win1252");
console.log(bytes.toString("hex"), iconv.decode(bytes, "win1252"), iconv.decode(Buffer.from([0x82, 0xb1]), "Shift_JIS"));
