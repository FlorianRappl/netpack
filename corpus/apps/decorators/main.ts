import "reflect-metadata";
import { Expose, plainToInstance, Transform, Type } from "class-transformer";
import { IsEmail, IsInt, Min, validate, ValidateNested } from "class-validator";

class Address {
  @Expose()
  city!: string;
}

class User {
  @IsEmail()
  email!: string;

  @IsInt()
  @Min(18)
  age!: number;

  @Transform(({ value }) => value.trim())
  name!: string;

  @Type(() => Address)
  @ValidateNested()
  address!: Address;

  @Type()
  created!: Date;
}

const user = plainToInstance(User, { email: "nobody", age: 7, name: " A ", address: { city: "X" }, created: "2024-01-01" });
const errors = await validate(user);

console.log(user instanceof User, user.address instanceof Address, user.created instanceof Date, JSON.stringify(user.name));
console.log(errors.map((m) => `${m.property}: ${Object.keys(m.constraints ?? { nested: true }).join()}`).join("; "));
console.log(Reflect.getMetadata("design:type", User.prototype, "address") === Address);
