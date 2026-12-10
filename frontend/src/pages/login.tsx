import { Navigate, useNavigate, useSearchParams } from "react-router-dom";
import { useQuery } from "@tanstack/react-query";
import { motion } from "framer-motion";
import { ArrowRight } from "lucide-react";
import { api } from "@/lib/api";
import { useAuth } from "@/stores/auth";
import { Button } from "@/components/ui/button";
import { FormError, Spinner } from "@/components/app/common";
import { PoweredBy } from "@/components/app/powered-by";
import { LoginBackdrop, LoginHero } from "@/components/app/login-hero";

type LoginConfig = {
  ssoEnabled: boolean;
  testLogin: boolean;
  testEmail: string | null;
};

const MsLogo = () => (
  <svg viewBox="0 0 21 21" className="size-5" aria-hidden="true">
    <rect x="1" y="1" width="9" height="9" fill="#f25022" />
    <rect x="11" y="1" width="9" height="9" fill="#7fba00" />
    <rect x="1" y="11" width="9" height="9" fill="#00a4ef" />
    <rect x="11" y="11" width="9" height="9" fill="#ffb900" />
  </svg>
);

export default function LoginPage() {
  const user = useAuth((s) => s.user);
  const testLogin = useAuth((s) => s.testLogin);
  const nav = useNavigate();
  const [sp] = useSearchParams();
  const next = sp.get("next");
  const dest =
    next && next.startsWith("/") && !next.startsWith("//") ? next : "/";
  const error = sp.get("error") ?? "";
  const cfg = useQuery({
    queryKey: ["login-config"],
    queryFn: () => api.get<LoginConfig>("/api/auth/config"),
  });
  if (user) return <Navigate to={dest} replace />;

  return (
    <div className="relative flex min-h-screen flex-col overflow-hidden bg-[#0e1013] lg:flex-row">
      <LoginBackdrop />
      <LoginHero />
      <section className="relative z-10 flex items-center justify-center p-5 pb-14 lg:w-[480px] lg:shrink-0 lg:py-10 lg:pr-10 lg:pl-6">
        <PoweredBy className="absolute right-6 bottom-4 text-white/45 [&_a]:text-white/70 [&_a:hover]:text-white" />
        <div className="w-full max-w-[420px] rounded-[28px] bg-white p-7 shadow-[0_30px_80px_rgba(0,0,0,.55)] sm:p-9">
          <div className="mb-8 flex items-center justify-between">
            <img
              src="/brand/amaron-brute.png"
              alt="Amaron Brute"
              className="h-10 w-auto"
            />
            <img
              src="/brand/amara-raja.png"
              alt="Amara Raja"
              className="h-11 w-auto"
            />
          </div>
          <motion.div
            initial={{ opacity: 0, x: 16 }}
            animate={{ opacity: 1, x: 0 }}
            transition={{ duration: 0.18 }}
          >
            <h2 className="mb-1.5 font-heading text-[23px] font-bold tracking-tight">
              Sign in
            </h2>
            <p className="mb-6 text-[13.5px] text-muted-foreground">
              Use your Amararaja Microsoft account — the same one you use for
              Outlook and Teams. No password to remember.
            </p>
            <FormError>{error}</FormError>
            {cfg.isLoading ? (
              <div className="flex justify-center py-4">
                <Spinner />
              </div>
            ) : (
              <div className="grid gap-3">
                {cfg.data?.ssoEnabled && (
                  <Button
                    type="button"
                    size="lg"
                    variant="outline"
                    className="h-11 w-full rounded-xl text-sm font-extrabold"
                    onClick={() =>
                      window.location.assign("/api/auth/sso/login")
                    }
                  >
                    <MsLogo /> Sign in with Microsoft
                  </Button>
                )}
                {cfg.data?.testLogin && cfg.data.testEmail && (
                  <Button
                    type="button"
                    size="lg"
                    className="h-11 w-full rounded-xl text-sm font-extrabold"
                    onClick={async () => {
                      await testLogin(cfg.data!.testEmail!);
                      nav(dest, { replace: true });
                    }}
                  >
                    Test sign-in <ArrowRight />
                  </Button>
                )}
                {!cfg.data?.ssoEnabled && !cfg.data?.testLogin && (
                  <p className="text-sm text-destructive">
                    Sign-in is not configured. Please contact Admin.
                  </p>
                )}
              </div>
            )}
            <p className="mt-5 text-center text-xs text-muted-foreground">
              New here? Signing in creates your account. Admin sets your access
              level.
            </p>
          </motion.div>
        </div>
      </section>
    </div>
  );
}