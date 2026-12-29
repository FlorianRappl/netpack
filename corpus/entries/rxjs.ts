import { from, interval, lastValueFrom } from "rxjs";
import { concatMap, map, reduce, take } from "rxjs/operators";

const sum = await lastValueFrom(interval(1).pipe(take(4), concatMap((n) => from([n, n * 10])), map((n) => n + 1), reduce((a, b) => a + b, 0)));
console.log(sum);
