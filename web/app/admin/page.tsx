import { redirect } from "next/navigation";

export default function AdminRedirectPage() {
  redirect("/manage?tab=accounts");
}
